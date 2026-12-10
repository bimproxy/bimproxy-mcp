// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Overlay;

/// <summary>Where the overlay is pinned, in screen pixels, as last read from Revit.</summary>
public sealed class AnchorSnapshot
{
    /// <summary>Gets an empty snapshot (nothing known yet).</summary>
    public static AnchorSnapshot Unknown { get; } = new(false, 0, 0, 0, 0, false);

    /// <summary>Initializes a new instance.</summary>
    /// <param name="hasArea">Whether an anchor area is known.</param>
    /// <param name="left">Area left edge in pixels.</param>
    /// <param name="top">Area top edge in pixels.</param>
    /// <param name="right">Area right edge in pixels.</param>
    /// <param name="bottom">Area bottom edge in pixels.</param>
    /// <param name="isMinimized">Whether the Revit main window is minimized.</param>
    /// <param name="isMainWindow">Whether the area is the whole main window (no view open): the ribbon must be skipped.</param>
    public AnchorSnapshot(bool hasArea, int left, int top, int right, int bottom, bool isMinimized, bool isMainWindow = false)
    {
        IsMainWindow = isMainWindow;
        HasArea = hasArea;
        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
        IsMinimized = isMinimized;
    }

    /// <summary>Gets a value indicating whether an anchor area is known.</summary>
    public bool HasArea { get; }

    /// <summary>Gets the area left edge in pixels.</summary>
    public int Left { get; }

    /// <summary>Gets the area top edge in pixels.</summary>
    public int Top { get; }

    /// <summary>Gets the area right edge in pixels.</summary>
    public int Right { get; }

    /// <summary>Gets the area bottom edge in pixels.</summary>
    public int Bottom { get; }

    /// <summary>Gets a value indicating whether the area is the whole main window, so the ribbon height must be skipped.</summary>
    public bool IsMainWindow { get; }

    /// <summary>Gets a value indicating whether the Revit main window is minimized (overlay hidden).</summary>
    public bool IsMinimized { get; }
}

/// <summary>
/// Reads the top-right anchor area from Revit on the main thread, inside a Revit API context: the active view's drawing
/// area first, then the drawing area of the window, then the main window below the ribbon. The overlay asks for a reading
/// with <see cref="Request"/> (an <see cref="ExternalEvent"/>), never from a background thread.
/// </summary>
public sealed class OverlayAnchorReader : IExternalEventHandler, IDisposable
{
    private readonly ExternalEvent _event;
    private bool _disposed;

    /// <summary>Initializes a new instance. Must be created in a Revit API context (add-in start-up).</summary>
    public OverlayAnchorReader()
    {
        // ExternalEvent.Create: since Revit 2011.
        _event = ExternalEvent.Create(this);
    }

    /// <summary>Raised on the Revit main thread when a new reading is available.</summary>
    public event EventHandler? Updated;

    /// <summary>Gets the latest reading.</summary>
    public AnchorSnapshot Latest { get; private set; } = AnchorSnapshot.Unknown;

    /// <summary>Gets when <see cref="Latest"/> was read through the Revit API, or null before the first reading.</summary>
    public DateTimeOffset? LatestReadAt { get; private set; }

    /// <summary>Gets when the oldest reading request still waiting for Revit was made, or null when none is pending.</summary>
    public DateTimeOffset? PendingSince { get; private set; }

    /// <summary>Gets the id of the active document as of the last reading, or null when no document is open.</summary>
    public string? ActiveDocumentId { get; private set; }

    /// <summary>Gets a value indicating whether the active document is workshared, as of the last reading.</summary>
    public bool ActiveDocumentIsWorkshared { get; private set; }

    /// <summary>Asks Revit for a new reading as soon as it is idle.</summary>
    public void Request()
    {
        if (!_disposed)
        {
            PendingSince ??= DateTimeOffset.UtcNow;
            // ExternalEvent.Raise: since Revit 2011. The returned request status is not needed: the next tick asks again.
            _ = _event.Raise();
        }
    }

    /// <inheritdoc />
    public string GetName() => "BIMproxy overlay anchor";

    /// <inheritdoc />
    public void Execute(UIApplication app)
    {
        if (app is null)
        {
            throw new ArgumentNullException(nameof(app));
        }

        Latest = Read(app);
        ReadActiveDocument(app);
        LatestReadAt = DateTimeOffset.UtcNow;
        PendingSince = null;
        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _event.Dispose();
    }

#pragma warning disable CA1031 // The anchor is cosmetic: any Revit failure while reading it keeps the previous reading.
    private AnchorSnapshot Read(UIApplication app)
    {
        try
        {
            // UIApplication.MainWindowExtents: since Revit 2011.
            Rectangle main = app.MainWindowExtents;
            if (!OverlayPlacement.IsUsable(main.Left, main.Top, main.Right, main.Bottom))
            {
                return new AnchorSnapshot(false, 0, 0, 0, 0, isMinimized: true);
            }

            Rectangle? view = ReadActiveViewRectangle(app);
            if (view is not null && OverlayPlacement.IsUsable(view.Left, view.Top, view.Right, view.Bottom))
            {
                return new AnchorSnapshot(true, view.Left, view.Top, view.Right, view.Bottom, isMinimized: false);
            }

            // UIApplication.DrawingAreaExtents: since Revit 2011; null when no project is open.
            Rectangle? area = app.DrawingAreaExtents;
            if (area is not null && OverlayPlacement.IsUsable(area.Left, area.Top, area.Right, area.Bottom))
            {
                return new AnchorSnapshot(true, area.Left, area.Top, area.Right, area.Bottom, isMinimized: false);
            }

            // No view open: the main window below the ribbon (the ribbon height is scaled by the controller).
            return new AnchorSnapshot(true, main.Left, main.Top, main.Right, main.Bottom, isMinimized: false, isMainWindow: true);
        }
        catch (Exception)
        {
            return Latest;
        }
    }

    // The active document, on the Revit main thread (this runs in an ExternalEvent): its id is what the pending set is keyed by.
#pragma warning disable CA1031 // Cosmetic: any Revit failure leaves the previous reading.
    private void ReadActiveDocument(UIApplication app)
    {
        try
        {
            // UIApplication.ActiveUIDocument, UIDocument.Document: since Revit 2011 or earlier.
            Document? document = app.ActiveUIDocument?.Document;
            if (document is null || document.IsLinked)
            {
                ActiveDocumentId = null;
                ActiveDocumentIsWorkshared = false;
                return;
            }

            // Document.CreationGUID: since Revit 2016. PathName, Title, IsWorkshared: since Revit 2008 or earlier.
            ActiveDocumentId = DocumentIds.Compute(document.CreationGUID, document.PathName, document.Title);
            ActiveDocumentIsWorkshared = document.IsWorkshared;
        }
        catch (Exception)
        {
            // Keep the previous reading.
        }
    }
#pragma warning restore CA1031

    private static Rectangle? ReadActiveViewRectangle(UIApplication app)
    {
        UIDocument? uiDocument = app.ActiveUIDocument;
        if (uiDocument is null)
        {
            return null;
        }

        // UIDocument.ActiveGraphicalView: since Revit 2015.
        View? active = uiDocument.ActiveGraphicalView;
        if (active is null)
        {
            return null;
        }

        // UIDocument.GetOpenUIViews, UIView.ViewId, UIView.GetWindowRectangle: since Revit 2013 or earlier.
        foreach (UIView uiView in uiDocument.GetOpenUIViews())
        {
            if (uiView.ViewId.Equals(active.Id))
            {
                return uiView.GetWindowRectangle();
            }
        }

        return null;
    }
#pragma warning restore CA1031
}
