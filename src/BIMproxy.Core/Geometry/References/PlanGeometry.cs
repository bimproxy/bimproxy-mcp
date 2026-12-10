// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Geometry.References;

/// <summary>Outcome of the search of the nearest candidate.</summary>
public enum NearestOutcome
{
    /// <summary>One candidate is the nearest.</summary>
    Found = 0,

    /// <summary>No candidate within the radius.</summary>
    None = 1,

    /// <summary>Two distinct candidates are at the same distance.</summary>
    Tie = 2,
}

/// <summary>
/// Pure plan geometry of the point references (ADR 0033): double precision, never rounded. A grid intersection is the exact
/// intersection of the two lines, not a number rounded to the millimetre.
/// </summary>
public static class PlanGeometry
{
    /// <summary>Radius of a <c>near</c> reference, in metres.</summary>
    public const double SnapRadiusMetres = 0.30;

    /// <summary>Two candidates whose distances differ by less than this (metres) are a tie.</summary>
    public const double TieToleranceMetres = 0.001;

    /// <summary>Intersection of the two infinite lines through the segments, or null when they are parallel.</summary>
    /// <param name="a">First line.</param>
    /// <param name="b">Second line.</param>
    /// <returns>The intersection, or null.</returns>
    public static LineIntersection? IntersectLines(PlanLine a, PlanLine b)
    {
        double rx = a.X2 - a.X1;
        double ry = a.Y2 - a.Y1;
        double sx = b.X2 - b.X1;
        double sy = b.Y2 - b.Y1;
        double denominator = (rx * sy) - (ry * sx);
        if (Math.Abs(denominator) <= 1e-9 * Math.Sqrt((rx * rx) + (ry * ry)) * Math.Sqrt((sx * sx) + (sy * sy)))
        {
            return null;
        }

        double qx = b.X1 - a.X1;
        double qy = b.Y1 - a.Y1;
        double t = ((qx * sy) - (qy * sx)) / denominator;
        double u = ((qx * ry) - (qy * rx)) / denominator;
        return new LineIntersection(new PlanXY(a.X1 + (rx * t), a.Y1 + (ry * t)), t, u);
    }

    /// <summary>Intersection of two segments (both parameters within 0 to 1), or null: what <c>create_column</c> uses on grids.</summary>
    /// <param name="a">First segment.</param>
    /// <param name="b">Second segment.</param>
    /// <returns>The intersection, or null when parallel or when the segments do not cross.</returns>
    public static PlanXY? IntersectSegments(PlanLine a, PlanLine b) =>
        IntersectLines(a, b) is { } hit && hit.T is >= 0 and <= 1 && hit.U is >= 0 and <= 1 ? hit.Point : null;

    /// <summary>Point at a normalized position of a segment (0 start, 1 end).</summary>
    /// <param name="line">The segment.</param>
    /// <param name="at">Position, 0 to 1 included.</param>
    /// <returns>The point.</returns>
    public static PlanXY PointAt(PlanLine line, double at) =>
        new(line.X1 + ((line.X2 - line.X1) * at), line.Y1 + ((line.Y2 - line.Y1) * at));

    /// <summary>Point at a distance from one end of a segment, or null when it is beyond the other end or the segment is empty.</summary>
    /// <param name="line">The segment.</param>
    /// <param name="fromEnd">True to measure from the end.</param>
    /// <param name="distance">Distance, 0 or more, in the unit of the line.</param>
    /// <returns>The point, or null.</returns>
    public static PlanXY? PointAtDistance(PlanLine line, bool fromEnd, double distance)
    {
        double length = line.Length;
        if (length <= 0 || distance < 0 || distance > length)
        {
            return null;
        }

        double t = distance / length;
        return PointAt(line, fromEnd ? 1 - t : t);
    }

    /// <summary>Finds the candidate nearest to a point, within a radius; candidates closer than 1e-6 to each other are the same point.</summary>
    /// <param name="x">X of the point.</param>
    /// <param name="y">Y of the point.</param>
    /// <param name="candidates">The candidates, in the same unit.</param>
    /// <param name="radius">Radius.</param>
    /// <param name="tieTolerance">Two distinct candidates whose distances differ by less than this are a tie.</param>
    /// <param name="found">The nearest candidate when <see cref="NearestOutcome.Found"/>.</param>
    /// <returns>The outcome.</returns>
    public static NearestOutcome Nearest(double x, double y, IEnumerable<PlanXY> candidates, double radius, double tieTolerance, out PlanXY found)
    {
        found = default;
        var distinct = new List<(PlanXY Point, double Distance)>();
        foreach (PlanXY c in candidates)
        {
            double d = Math.Sqrt(((c.X - x) * (c.X - x)) + ((c.Y - y) * (c.Y - y)));
            if (d > radius)
            {
                continue;
            }

            bool duplicate = false;
            foreach ((PlanXY Point, double Distance) known in distinct)
            {
                if (Math.Abs(known.Point.X - c.X) < 1e-6 && Math.Abs(known.Point.Y - c.Y) < 1e-6)
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
            {
                distinct.Add((c, d));
            }
        }

        if (distinct.Count == 0)
        {
            return NearestOutcome.None;
        }

        distinct.Sort((p, q) => p.Distance.CompareTo(q.Distance));
        found = distinct[0].Point;
        return distinct.Count > 1 && distinct[1].Distance - distinct[0].Distance < tieTolerance
            ? NearestOutcome.Tie
            : NearestOutcome.Found;
    }
}
