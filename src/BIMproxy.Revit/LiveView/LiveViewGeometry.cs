// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Core.LiveView;

namespace BIMproxy.Revit.LiveView;

/// <summary>One highlighted element's bounding box in Revit model space (internal feet), stored as 8 transformed corners.</summary>
/// <param name="Corners">
/// 8 corners in standard box order:
/// 0=(minX,minY,minZ), 1=(maxX,minY,minZ), 2=(maxX,maxY,minZ), 3=(minX,maxY,minZ),
/// 4=(minX,minY,maxZ), 5=(maxX,minY,maxZ), 6=(maxX,maxY,maxZ), 7=(minX,maxY,maxZ).
/// </param>
internal sealed record HighlightBox(XYZ[] Corners);

/// <summary>Immutable snapshot rendered by <see cref="LiveViewServer"/>.</summary>
internal sealed record LiveViewSnapshot(
    long Generation,
    string DocumentId,
    Guid DocumentCreationGuid,
    IReadOnlyList<string> UniqueIds,
    IReadOnlyList<HighlightBox> Boxes,
    XYZ OutlineMin,
    XYZ OutlineMax,
    byte AccentR,
    byte AccentG,
    byte AccentB,
    DateTimeOffset ActivatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>Diagnostic status snapshot of the live-view DirectContext3D server.</summary>
/// <param name="Registered">True when the server is registered in Revit's DirectContext3D ExternalService.</param>
/// <param name="Enabled">True when the user setting "Show the AI's actions in the view" is on.</param>
/// <param name="Active">True when a non-empty highlight is currently active and enabled.</param>
/// <param name="ElementCount">Number of highlighted elements (at most 200).</param>
/// <param name="BoxCount">Number of elements that yielded a drawable bounding box.</param>
/// <param name="DocumentId">Document id of the active highlight, or null when inactive.</param>
/// <param name="UniqueIds">Unique ids of the highlighted elements, or empty when inactive.</param>
/// <param name="Generation">Monotonic highlight generation counter.</param>
public sealed record LiveViewStatus(
    bool Registered,
    bool Enabled,
    bool Active,
    int ElementCount,
    int BoxCount,
    string? DocumentId,
    IReadOnlyList<string> UniqueIds,
    long Generation);

/// <summary>
/// Extracts bounding-box highlight geometry on Revit's main thread without modifying the document.
/// </summary>
internal static class LiveViewGeometry
{
    /// <summary>Small outward padding (~6 mm) to avoid z-fighting with element faces and keep planar elements visible.</summary>
    internal const double BoxInflationFeet = 0.02;

    /// <summary>12 edges of an 8-corner bounding box.</summary>
    internal static readonly (int A, int B)[] BoxEdges =
    [
        (0, 1), (1, 2), (2, 3), (3, 0),
        (4, 5), (5, 6), (6, 7), (7, 4),
        (0, 4), (1, 5), (2, 6), (3, 7),
    ];

    /// <summary>6 outward-facing CCW quads of an 8-corner bounding box (2 triangles per face = 12 triangles per box).</summary>
    internal static readonly (int A, int B, int C, int D)[] BoxFaces =
    [
        (0, 3, 2, 1), // -Z (bottom)
        (4, 5, 6, 7), // +Z (top)
        (0, 1, 5, 4), // -Y (front)
        (3, 7, 6, 2), // +Y (back)
        (0, 4, 7, 3), // -X (left)
        (1, 2, 6, 5), // +X (right)
    ];

    /// <summary>
    /// Builds bounding-box highlight geometry for <paramref name="elements"/> (capped at <see cref="LiveViewSelector.MaxHighlightedElements"/>).
    /// Returns only the elements that yielded a valid drawable bounding box.
    /// </summary>
    internal static bool TryBuildBoxes(
        IReadOnlyList<Element> elements,
        View? activeView,
        out List<HighlightBox> boxes,
        out List<string> highlightedUniqueIds,
        out XYZ outlineMin,
        out XYZ outlineMax)
    {
        int limit = Math.Min(elements.Count, LiveViewSelector.MaxHighlightedElements);
        boxes = new List<HighlightBox>(limit);
        highlightedUniqueIds = new List<string>(limit);

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        double maxZ = double.NegativeInfinity;

        for (int i = 0; i < limit; i++)
        {
            Element element = elements[i];
            if (!element.IsValidObject)
            {
                continue;
            }

            // Element.get_BoundingBox(View): since Revit 2011. Try active view first, then model-wide box.
            BoundingBoxXYZ? bb = TryGetBoundingBox(element, activeView) ?? TryGetBoundingBox(element, null);
            if (bb is null || !TryExtractCorners(bb, out XYZ[] corners))
            {
                continue;
            }

            boxes.Add(new HighlightBox(corners));
            highlightedUniqueIds.Add(element.UniqueId);
            for (int c = 0; c < corners.Length; c++)
            {
                XYZ pt = corners[c];
                if (pt.X < minX)
                {
                    minX = pt.X;
                }

                if (pt.Y < minY)
                {
                    minY = pt.Y;
                }

                if (pt.Z < minZ)
                {
                    minZ = pt.Z;
                }

                if (pt.X > maxX)
                {
                    maxX = pt.X;
                }

                if (pt.Y > maxY)
                {
                    maxY = pt.Y;
                }

                if (pt.Z > maxZ)
                {
                    maxZ = pt.Z;
                }
            }
        }

        if (boxes.Count == 0 || !IsFinite(minX) || !IsFinite(maxX))
        {
            outlineMin = XYZ.Zero;
            outlineMax = XYZ.Zero;
            return false;
        }

        outlineMin = new XYZ(minX, minY, minZ);
        outlineMax = new XYZ(maxX, maxY, maxZ);
        return true;
    }

    private static BoundingBoxXYZ? TryGetBoundingBox(Element element, View? view)
    {
        try
        {
            return element.get_BoundingBox(view);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Some non-graphical elements (types, views, templates) have no bounding box in a given view.
            return null;
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // View is incompatible with bounding box queries for this element.
            return null;
        }
    }

    private static bool TryExtractCorners(BoundingBoxXYZ bb, out XYZ[] corners)
    {
        XYZ? min = bb.Min;
        XYZ? max = bb.Max;
        if (min is null || max is null || !IsFinite(min) || !IsFinite(max))
        {
            corners = Array.Empty<XYZ>();
            return false;
        }

        double loX = Math.Min(min.X, max.X) - BoxInflationFeet;
        double loY = Math.Min(min.Y, max.Y) - BoxInflationFeet;
        double loZ = Math.Min(min.Z, max.Z) - BoxInflationFeet;
        double hiX = Math.Max(min.X, max.X) + BoxInflationFeet;
        double hiY = Math.Max(min.Y, max.Y) + BoxInflationFeet;
        double hiZ = Math.Max(min.Z, max.Z) + BoxInflationFeet;

        Transform? transform = bb.Transform;
        bool applyTransform = transform is not null && !transform.IsIdentity;

        corners =
        [
            TransformPoint(new XYZ(loX, loY, loZ), transform, applyTransform),
            TransformPoint(new XYZ(hiX, loY, loZ), transform, applyTransform),
            TransformPoint(new XYZ(hiX, hiY, loZ), transform, applyTransform),
            TransformPoint(new XYZ(loX, hiY, loZ), transform, applyTransform),
            TransformPoint(new XYZ(loX, loY, hiZ), transform, applyTransform),
            TransformPoint(new XYZ(hiX, loY, hiZ), transform, applyTransform),
            TransformPoint(new XYZ(hiX, hiY, hiZ), transform, applyTransform),
            TransformPoint(new XYZ(loX, hiY, hiZ), transform, applyTransform),
        ];

        for (int i = 0; i < corners.Length; i++)
        {
            if (!IsFinite(corners[i]))
            {
                corners = Array.Empty<XYZ>();
                return false;
            }
        }

        return true;
    }

    private static XYZ TransformPoint(XYZ pt, Transform? transform, bool apply) =>
        apply && transform is not null ? transform.OfPoint(pt) : pt;

    private static bool IsFinite(XYZ pt) => IsFinite(pt.X) && IsFinite(pt.Y) && IsFinite(pt.Z);

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
