// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Tools.Sheets;

namespace BIMproxy.Core.Geometry;

/// <summary>An axis-aligned rectangle on a sheet, in metres from the sheet origin.</summary>
/// <param name="MinX">Left.</param>
/// <param name="MinY">Bottom.</param>
/// <param name="MaxX">Right.</param>
/// <param name="MaxY">Top.</param>
public readonly record struct SheetRect(double MinX, double MinY, double MaxX, double MaxY)
{
    /// <summary>Gets the horizontal centre.</summary>
    public double CentreX => (MinX + MaxX) / 2;

    /// <summary>Gets the vertical centre.</summary>
    public double CentreY => (MinY + MaxY) / 2;
}

/// <summary>Pure geometry of sheet layout checks and viewport alignment (metres on the sheet).</summary>
public static class SheetLayoutGeometry
{
    /// <summary>Tolerance of the comparisons, in metres (0.1 mm).</summary>
    public const double Tolerance = 1e-4;

    /// <summary>Returns whether two rectangles share some area (touching edges do not overlap).</summary>
    /// <param name="a">First rectangle.</param>
    /// <param name="b">Second rectangle.</param>
    /// <returns>True when they overlap.</returns>
    public static bool Overlap(SheetRect a, SheetRect b) =>
        a.MinX < b.MaxX - Tolerance
        && b.MinX < a.MaxX - Tolerance
        && a.MinY < b.MaxY - Tolerance
        && b.MinY < a.MaxY - Tolerance;

    /// <summary>Returns whether <paramref name="inner"/> lies inside <paramref name="frame"/>.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="inner">The rectangle tested.</param>
    /// <returns>True when inside, within the tolerance.</returns>
    public static bool IsInside(SheetRect frame, SheetRect inner) =>
        inner.MinX >= frame.MinX - Tolerance
        && inner.MinY >= frame.MinY - Tolerance
        && inner.MaxX <= frame.MaxX + Tolerance
        && inner.MaxY <= frame.MaxY + Tolerance;

    /// <summary>Lists the pairs of rectangles that overlap, by index, in order.</summary>
    /// <param name="rectangles">The rectangles.</param>
    /// <returns>The overlapping pairs (first index smaller than second).</returns>
    public static IReadOnlyList<(int First, int Second)> FindOverlaps(IReadOnlyList<SheetRect> rectangles)
    {
        if (rectangles is null)
        {
            throw new ArgumentNullException(nameof(rectangles));
        }

        var pairs = new List<(int, int)>();
        for (int i = 0; i < rectangles.Count; i++)
        {
            for (int j = i + 1; j < rectangles.Count; j++)
            {
                if (Overlap(rectangles[i], rectangles[j]))
                {
                    pairs.Add((i, j));
                }
            }
        }

        return pairs;
    }

    /// <summary>Lists the rectangles that are not inside the frame, by index.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="rectangles">The rectangles.</param>
    /// <returns>Indexes of the rectangles that leave the frame.</returns>
    public static IReadOnlyList<int> FindOutside(SheetRect frame, IReadOnlyList<SheetRect> rectangles)
    {
        if (rectangles is null)
        {
            throw new ArgumentNullException(nameof(rectangles));
        }

        var outside = new List<int>();
        for (int i = 0; i < rectangles.Count; i++)
        {
            if (!IsInside(frame, rectangles[i]))
            {
                outside.Add(i);
            }
        }

        return outside;
    }

    /// <summary>Returns the translation that lines the anchor of <paramref name="moving"/> up with that of <paramref name="reference"/>.</summary>
    /// <param name="reference">Box of the reference viewport.</param>
    /// <param name="moving">Box of the viewport to move.</param>
    /// <param name="anchor"><see cref="ViewportAnchors.Center"/> or <see cref="ViewportAnchors.BottomLeft"/>.</param>
    /// <returns>The translation to apply to the moving viewport, in metres.</returns>
    public static (double Dx, double Dy) AlignOffset(SheetRect reference, SheetRect moving, string anchor) =>
        anchor switch
        {
            ViewportAnchors.Center => (reference.CentreX - moving.CentreX, reference.CentreY - moving.CentreY),
            ViewportAnchors.BottomLeft => (reference.MinX - moving.MinX, reference.MinY - moving.MinY),
            _ => throw new ArgumentOutOfRangeException(nameof(anchor), anchor, "Unknown viewport anchor."),
        };
}
