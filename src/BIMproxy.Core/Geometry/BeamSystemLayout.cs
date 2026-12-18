// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Geometry;

/// <summary>How many beams a beam system lays out, so an absurd spacing is refused before Revit tries to build it.</summary>
public static class BeamSystemLayout
{
    /// <summary>Maximum number of beams of one beam system.</summary>
    public const int MaxBeams = 200;

    /// <summary>
    /// Estimates the beams of a fixed-distance layout: the beams run along the direction edge and are spaced across the
    /// width of the outline measured perpendicular to that edge. The outline and the spacing share one unit.
    /// </summary>
    /// <param name="outline">Corners of the closed outline</param>
    /// <param name="directionEdge">Index of the edge the beams run along</param>
    /// <param name="spacing">Distance between two beams, positive</param>
    /// <returns>The number of beams, at least 1, capped at <see cref="int.MaxValue"/></returns>
    public static int ExpectedBeams(IReadOnlyList<(double X, double Y)> outline, int directionEdge, double spacing)
    {
        if (outline is null)
        {
            throw new ArgumentNullException(nameof(outline));
        }

        if (directionEdge < 0 || directionEdge >= outline.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(directionEdge));
        }

        if (!(spacing > 0) || double.IsInfinity(spacing))
        {
            throw new ArgumentOutOfRangeException(nameof(spacing));
        }

        (double X, double Y) from = outline[directionEdge];
        (double X, double Y) to = outline[(directionEdge + 1) % outline.Count];
        double dx = to.X - from.X;
        double dy = to.Y - from.Y;
        double length = Math.Sqrt((dx * dx) + (dy * dy));
        if (length <= 0)
        {
            return 1;
        }

        // The unit normal of the edge: the width of the outline along it is the extent the beams are spread over.
        double nx = -dy / length;
        double ny = dx / length;
        double min = double.MaxValue;
        double max = double.MinValue;
        foreach ((double x, double y) in outline)
        {
            double across = (x * nx) + (y * ny);
            min = Math.Min(min, across);
            max = Math.Max(max, across);
        }

        double beams = Math.Floor((max - min) / spacing) + 1;
        return beams >= int.MaxValue ? int.MaxValue : (int)beams;
    }
}
