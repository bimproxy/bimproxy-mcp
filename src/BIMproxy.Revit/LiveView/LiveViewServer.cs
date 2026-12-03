// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.DirectContext3D;
using Autodesk.Revit.DB.ExternalService;
using BIMproxy.Revit.Documents;

namespace BIMproxy.Revit.LiveView;

/// <summary>
/// Revit <see cref="IDirectContext3DServer"/> that draws temporary bounding-box edges and light transparent
/// fills in the BIMproxy accent color without modifying the document or the user's selection
/// (docs/adr/0021-live-view.md). Buffers are built once per action and reused across frames.
/// </summary>
internal sealed class LiveViewServer : IDirectContext3DServer, IDisposable
{
    /// <summary>Stable GUID identifying the BIMproxy Live View DirectContext3D server.</summary>
    public static readonly Guid ServerId = new("7c2b9e14-58d3-4b6f-a1e8-9f3c2d4e6a48");

    // Subtle transparent box fill: ~18% opacity (transparency = 0.82 on [0..1], 210 on [0..255]).
    private const double FillEffectTransparency = 0.82;
    private const uint FillVertexTransparency = 210;

    private readonly object _stateGate = new();
    private readonly object _renderGate = new();

    private bool _enabled = true;
    private LiveViewSnapshot? _snapshot;
    private long _lastGeneration;
    private bool _disposed;

    // GPU buffers cached per snapshot generation so RenderScene builds once per action, never per frame.
    private long _builtGeneration = -1;
    private VertexBuffer? _lineVertexBuffer;
    private IndexBuffer? _lineIndexBuffer;
    private VertexFormat? _lineVertexFormat;
    private EffectInstance? _lineEffect;
    private int _lineVertexCount;
    private int _lineIndexCount;
    private int _linePrimitiveCount;

    private VertexBuffer? _fillVertexBuffer;
    private IndexBuffer? _fillIndexBuffer;
    private VertexFormat? _fillVertexFormat;
    private EffectInstance? _fillEffect;
    private int _fillVertexCount;
    private int _fillIndexCount;
    private int _fillPrimitiveCount;

    /// <summary>Gets or sets whether drawing is enabled (mirrors the "Show the AI's actions in the view" setting).</summary>
    public bool IsEnabled
    {
        get
        {
            lock (_stateGate)
            {
                return _enabled;
            }
        }
    }

    /// <summary>Updates the enabled flag. Turning off immediately clears any active highlight.</summary>
    /// <param name="enabled">New enabled state.</param>
    /// <returns>True when an active highlight was cleared and views should be refreshed.</returns>
    public bool SetEnabled(bool enabled)
    {
        lock (_stateGate)
        {
            _enabled = enabled;
            if (!enabled && _snapshot is not null)
            {
                _snapshot = null;
                return true;
            }

            return false;
        }
    }

    /// <summary>Replaces the active highlight snapshot atomically.</summary>
    /// <param name="snapshot">New snapshot, or null to clear.</param>
    public void SetSnapshot(LiveViewSnapshot? snapshot)
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            if (snapshot is not null)
            {
                _lastGeneration = snapshot.Generation;
            }

            _snapshot = _enabled ? snapshot : null;
        }
    }

    /// <summary>Clears the active highlight only when the current snapshot matches <paramref name="expectedGeneration"/>.</summary>
    /// <param name="expectedGeneration">Generation to clear.</param>
    /// <returns>True if the snapshot was cleared; false if it was already cleared or replaced by a newer action.</returns>
    public bool ClearIfGeneration(long expectedGeneration)
    {
        lock (_stateGate)
        {
            if (_snapshot is not null && _snapshot.Generation == expectedGeneration)
            {
                _snapshot = null;
                return true;
            }

            return false;
        }
    }

    /// <summary>Clears any active highlight immediately.</summary>
    /// <returns>True if a highlight was active.</returns>
    public bool Clear()
    {
        lock (_stateGate)
        {
            if (_snapshot is null)
            {
                return false;
            }

            _snapshot = null;
            return true;
        }
    }

    /// <summary>Returns a thread-safe status snapshot for diagnostics and integration tests.</summary>
    /// <param name="isRegistered">Whether the server is currently registered with Revit.</param>
    /// <returns>The status snapshot.</returns>
    public LiveViewStatus GetStatus(bool isRegistered)
    {
        lock (_stateGate)
        {
            LiveViewSnapshot? snap = _enabled ? _snapshot : null;
            bool active = snap is not null && snap.UniqueIds.Count > 0;
            return new LiveViewStatus(
                Registered: isRegistered,
                Enabled: _enabled,
                Active: active,
                ElementCount: active ? snap!.UniqueIds.Count : 0,
                BoxCount: active ? snap!.Boxes.Count : 0,
                DocumentId: active ? snap!.DocumentId : null,
                UniqueIds: active ? snap!.UniqueIds : Array.Empty<string>(),
                Generation: snap?.Generation ?? _lastGeneration);
        }
    }

    /// <inheritdoc />
    public Guid GetServerId() => ServerId;

    /// <inheritdoc />
    public ExternalServiceId GetServiceId() => ExternalServices.BuiltInExternalServices.DirectContext3DService;

    /// <inheritdoc />
    public string GetName() => "BIMproxy Live View";

    /// <inheritdoc />
    public string GetVendorId() => "BIMproxy";

    /// <inheritdoc />
    public string GetDescription() => "Temporarily highlights elements read or modified by BIMproxy in the active view without changing the document.";

    /// <inheritdoc />
    public string GetApplicationId() => "BIMproxy";

    /// <inheritdoc />
    public string GetSourceId() => string.Empty;

    /// <inheritdoc />
    public bool UsesHandles() => false;

    /// <inheritdoc />
    public bool CanExecute(View dBView)
    {
        LiveViewSnapshot? snapshot = GetActiveSnapshot();
        if (snapshot is null || snapshot.Boxes.Count == 0 || dBView is null || !dBView.IsValidObject || dBView.IsTemplate)
        {
            return false;
        }

        if (!IsSupportedViewType(dBView.ViewType))
        {
            return false;
        }

        Document? doc = dBView.Document;
        if (doc is null || !doc.IsValidObject)
        {
            return false;
        }

        if (snapshot.DocumentCreationGuid != Guid.Empty)
        {
            return doc.CreationGUID == snapshot.DocumentCreationGuid;
        }

        return string.Equals(DocumentResolver.GetId(doc), snapshot.DocumentId, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public bool UseInTransparentPass(View dBView) => CanExecute(dBView);

    /// <inheritdoc />
    public Outline? GetBoundingBox(View dBView)
    {
        LiveViewSnapshot? snapshot = GetActiveSnapshot();
        if (snapshot is null || snapshot.Boxes.Count == 0)
        {
            return null;
        }

        if (dBView is not null && !CanExecute(dBView))
        {
            return null;
        }

        return new Outline(snapshot.OutlineMin, snapshot.OutlineMax);
    }

    /// <inheritdoc />
    public void RenderScene(View dBView, DisplayStyle displayStyle)
    {
        LiveViewSnapshot? snapshot = GetActiveSnapshot();
        if (snapshot is null || snapshot.Boxes.Count == 0)
        {
            return;
        }

        if (!DrawContext.IsAvailable() || DrawContext.IsInterrupted())
        {
            return;
        }

        // RenderScene may be invoked on a dedicated rendering thread (RevitAPI.xml): synchronize buffer access.
        lock (_renderGate)
        {
            if (_disposed)
            {
                return;
            }

            if (!EnsureBuffersBuiltLocked(snapshot))
            {
                return;
            }

            if (!DrawContext.IsTransparentPass())
            {
                if (_lineVertexBuffer is not null
                    && _lineIndexBuffer is not null
                    && _lineVertexFormat is not null
                    && _lineEffect is not null
                    && _linePrimitiveCount > 0)
                {
                    DrawContext.FlushBuffer(
                        _lineVertexBuffer,
                        _lineVertexCount,
                        _lineIndexBuffer,
                        _lineIndexCount,
                        _lineVertexFormat,
                        _lineEffect,
                        PrimitiveType.LineList,
                        0,
                        _linePrimitiveCount);
                }
            }
            else if (displayStyle != DisplayStyle.Wireframe)
            {
                if (_fillVertexBuffer is not null
                    && _fillIndexBuffer is not null
                    && _fillVertexFormat is not null
                    && _fillEffect is not null
                    && _fillPrimitiveCount > 0)
                {
                    DrawContext.FlushBuffer(
                        _fillVertexBuffer,
                        _fillVertexCount,
                        _fillIndexBuffer,
                        _fillIndexCount,
                        _fillVertexFormat,
                        _fillEffect,
                        PrimitiveType.TriangleList,
                        0,
                        _fillPrimitiveCount);
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _snapshot = null;
        }

        lock (_renderGate)
        {
            DisposeBuffersLocked();
        }
    }

    private LiveViewSnapshot? GetActiveSnapshot()
    {
        lock (_stateGate)
        {
            if (_disposed || !_enabled)
            {
                return null;
            }

            return _snapshot;
        }
    }

    private bool EnsureBuffersBuiltLocked(LiveViewSnapshot snapshot)
    {
        if (_builtGeneration == snapshot.Generation && AreBuffersValidLocked())
        {
            return true;
        }

        DisposeBuffersLocked();

        IReadOnlyList<HighlightBox> boxes = snapshot.Boxes;
        int boxCount = boxes.Count;
        if (boxCount == 0)
        {
            return false;
        }

        var lineAccent = new ColorWithTransparency(snapshot.AccentR, snapshot.AccentG, snapshot.AccentB, 0);
        var fillAccent = new ColorWithTransparency(snapshot.AccentR, snapshot.AccentG, snapshot.AccentB, FillVertexTransparency);
        var solidAccent = new Color(snapshot.AccentR, snapshot.AccentG, snapshot.AccentB);

        // 1. Line buffer: 8 vertices and 12 edges per box.
        int lineVertexCount = boxCount * 8;
        int linePrimitiveCount = boxCount * LiveViewGeometry.BoxEdges.Length;
        int lineIndexCount = linePrimitiveCount * 2;
        int lineVbFloats = VertexPositionColored.GetSizeInFloats() * lineVertexCount;
        int lineIbShorts = IndexLine.GetSizeInShortInts() * linePrimitiveCount;

        var lineVb = new VertexBuffer(lineVbFloats);
        lineVb.Map(lineVbFloats);
        VertexStreamPositionColored lineVStream = lineVb.GetVertexStreamPositionColored();
        for (int b = 0; b < boxCount; b++)
        {
            XYZ[] corners = boxes[b].Corners;
            for (int c = 0; c < 8; c++)
            {
                lineVStream.AddVertex(new VertexPositionColored(corners[c], lineAccent));
            }
        }

        lineVb.Unmap();

        var lineIb = new IndexBuffer(lineIbShorts);
        lineIb.Map(lineIbShorts);
        IndexStreamLine lineIStream = lineIb.GetIndexStreamLine();
        for (int b = 0; b < boxCount; b++)
        {
            int baseVertex = b * 8;
            for (int e = 0; e < LiveViewGeometry.BoxEdges.Length; e++)
            {
                (int a, int z) = LiveViewGeometry.BoxEdges[e];
                lineIStream.AddLine(new IndexLine(baseVertex + a, baseVertex + z));
            }
        }

        lineIb.Unmap();

        var lineFormat = new VertexFormat(VertexFormatBits.PositionColored);
        var lineEffect = new EffectInstance(VertexFormatBits.PositionColored);
        lineEffect.SetColor(solidAccent);
        lineEffect.SetDiffuseColor(solidAccent);
        lineEffect.SetAmbientColor(solidAccent);
        lineEffect.SetEmissiveColor(solidAccent);
        lineEffect.SetTransparency(0.0);

        // 2. Transparent fill buffer: 6 faces * 4 vertices = 24 vertices and 12 triangles per box.
        int fillVertexCount = boxCount * 24;
        int fillPrimitiveCount = boxCount * 12;
        int fillIndexCount = fillPrimitiveCount * 3;
        int fillVbFloats = VertexPositionNormalColored.GetSizeInFloats() * fillVertexCount;
        int fillIbShorts = IndexTriangle.GetSizeInShortInts() * fillPrimitiveCount;

        var fillVb = new VertexBuffer(fillVbFloats);
        fillVb.Map(fillVbFloats);
        VertexStreamPositionNormalColored fillVStream = fillVb.GetVertexStreamPositionNormalColored();

        var fillIb = new IndexBuffer(fillIbShorts);
        fillIb.Map(fillIbShorts);
        IndexStreamTriangle fillIStream = fillIb.GetIndexStreamTriangle();

        int vOffset = 0;
        for (int b = 0; b < boxCount; b++)
        {
            XYZ[] corners = boxes[b].Corners;
            for (int f = 0; f < LiveViewGeometry.BoxFaces.Length; f++)
            {
                (int ia, int ib, int ic, int id) = LiveViewGeometry.BoxFaces[f];
                XYZ pa = corners[ia];
                XYZ pb = corners[ib];
                XYZ pc = corners[ic];
                XYZ pd = corners[id];

                XYZ cross = (pb - pa).CrossProduct(pc - pa);
                XYZ normal = cross.GetLength() > 1e-9 ? cross.Normalize() : XYZ.BasisZ;

                fillVStream.AddVertex(new VertexPositionNormalColored(pa, normal, fillAccent));
                fillVStream.AddVertex(new VertexPositionNormalColored(pb, normal, fillAccent));
                fillVStream.AddVertex(new VertexPositionNormalColored(pc, normal, fillAccent));
                fillVStream.AddVertex(new VertexPositionNormalColored(pd, normal, fillAccent));

                fillIStream.AddTriangle(new IndexTriangle(vOffset, vOffset + 1, vOffset + 2));
                fillIStream.AddTriangle(new IndexTriangle(vOffset, vOffset + 2, vOffset + 3));
                vOffset += 4;
            }
        }

        fillVb.Unmap();
        fillIb.Unmap();

        var fillFormat = new VertexFormat(VertexFormatBits.PositionNormalColored);
        var fillEffect = new EffectInstance(VertexFormatBits.PositionNormalColored);
        fillEffect.SetColor(solidAccent);
        fillEffect.SetDiffuseColor(solidAccent);
        fillEffect.SetAmbientColor(solidAccent);
        fillEffect.SetEmissiveColor(solidAccent);
        fillEffect.SetTransparency(FillEffectTransparency);

        _lineVertexBuffer = lineVb;
        _lineIndexBuffer = lineIb;
        _lineVertexFormat = lineFormat;
        _lineEffect = lineEffect;
        _lineVertexCount = lineVertexCount;
        _lineIndexCount = lineIndexCount;
        _linePrimitiveCount = linePrimitiveCount;

        _fillVertexBuffer = fillVb;
        _fillIndexBuffer = fillIb;
        _fillVertexFormat = fillFormat;
        _fillEffect = fillEffect;
        _fillVertexCount = fillVertexCount;
        _fillIndexCount = fillIndexCount;
        _fillPrimitiveCount = fillPrimitiveCount;
        _builtGeneration = snapshot.Generation;
        return true;
    }

    private bool AreBuffersValidLocked() =>
        _lineVertexBuffer is { IsValidObject: true } && _lineVertexBuffer.IsValid()
        && _lineIndexBuffer is { IsValidObject: true } && _lineIndexBuffer.IsValid()
        && _lineVertexFormat is { IsValidObject: true } && _lineVertexFormat.IsValid()
        && _lineEffect is { IsValidObject: true } && _lineEffect.IsValid()
        && _fillVertexBuffer is { IsValidObject: true } && _fillVertexBuffer.IsValid()
        && _fillIndexBuffer is { IsValidObject: true } && _fillIndexBuffer.IsValid()
        && _fillVertexFormat is { IsValidObject: true } && _fillVertexFormat.IsValid()
        && _fillEffect is { IsValidObject: true } && _fillEffect.IsValid();

    private void DisposeBuffersLocked()
    {
        _lineVertexBuffer?.Dispose();
        _lineIndexBuffer?.Dispose();
        _lineVertexFormat?.Dispose();
        _lineEffect?.Dispose();
        _lineVertexBuffer = null;
        _lineIndexBuffer = null;
        _lineVertexFormat = null;
        _lineEffect = null;
        _lineVertexCount = 0;
        _lineIndexCount = 0;
        _linePrimitiveCount = 0;

        _fillVertexBuffer?.Dispose();
        _fillIndexBuffer?.Dispose();
        _fillVertexFormat?.Dispose();
        _fillEffect?.Dispose();
        _fillVertexBuffer = null;
        _fillIndexBuffer = null;
        _fillVertexFormat = null;
        _fillEffect = null;
        _fillVertexCount = 0;
        _fillIndexCount = 0;
        _fillPrimitiveCount = 0;
        _builtGeneration = -1;
    }

    private static bool IsSupportedViewType(ViewType viewType) => viewType is
        ViewType.ThreeD
        or ViewType.FloorPlan
        or ViewType.CeilingPlan
        or ViewType.Elevation
        or ViewType.Section
        or ViewType.AreaPlan
        or ViewType.EngineeringPlan
        or ViewType.Detail;
}
