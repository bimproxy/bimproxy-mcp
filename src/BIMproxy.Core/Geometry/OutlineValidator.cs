// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Geometry;

/// <summary>A 2D point in metres.</summary>
/// <param name="X">X in metres.</param>
/// <param name="Y">Y in metres.</param>
public readonly record struct Point2D(double X, double Y);

/// <summary>
/// Validates a closed 2D outline (floor, ceiling or roof footprint) before Revit sees it: 3 to 200 points, finite values,
/// no segment shorter than Revit's tolerance, not self-intersecting, not flat. Sketch-based elements fail often on bad
/// outlines; a clear error here is better than a Revit failure after the transaction started.
/// </summary>
public static class OutlineValidator
{
    /// <summary>Maximum number of points of one outline.</summary>
    public const int MaxPoints = 200;

    /// <summary>Validates an outline and returns its points without a repeated closing point.</summary>
    /// <param name="points">Points <c>[x, y]</c> in metres; the outline is closed implicitly (last point back to the first).</param>
    /// <param name="minSegmentMetres">Shortest segment accepted (Revit's short curve tolerance in metres).</param>
    /// <param name="parameterName">JSON parameter name for error messages.</param>
    /// <exception cref="BimproxyException">The outline is invalid.</exception>
    public static IReadOnlyList<Point2D> Validate(IReadOnlyList<IReadOnlyList<double>>? points, double minSegmentMetres, string parameterName = "outline")
    {
        if (points is null || points.Count < 3)
        {
            throw Invalid(parameterName, "needs at least 3 points", "Pass the corners in order, for example [[0,0],[10,0],[10,8],[0,8]].");
        }

        if (points.Count > MaxPoints + 1)
        {
            throw Invalid(parameterName, "has more than 200 points", "Simplify the outline or split the element.");
        }

        var result = new List<Point2D>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            IReadOnlyList<double>? point = points[i];
            if (point is null || point.Count != 2 || !IsFinite(point[0]) || !IsFinite(point[1]))
            {
                throw Invalid(parameterName, "has a point that is not [x, y] with two finite numbers", "Each point is [x, y] in metres.", i);
            }

            result.Add(new Point2D(point[0], point[1]));
        }

        // A closing point equal to the first one is accepted and removed.
        if (Distance(result[0], result[result.Count - 1]) < minSegmentMetres)
        {
            result.RemoveAt(result.Count - 1);
        }

        if (result.Count < 3)
        {
            throw Invalid(parameterName, "needs at least 3 distinct points", "Pass the corners in order, for example [[0,0],[10,0],[10,8],[0,8]].");
        }

        for (int i = 0; i < result.Count; i++)
        {
            if (Distance(result[i], result[(i + 1) % result.Count]) < minSegmentMetres)
            {
                throw Invalid(parameterName, "has two consecutive points too close to each other", "Remove duplicate points; every edge must be longer than a few millimetres.", i);
            }
        }

        if (FindSelfCrossing(result) is { } crossing)
        {
            throw Invalid(
                parameterName,
                "crosses itself (edge " + (crossing.First + 1).ToString(CultureInfo.InvariantCulture) + " crosses edge " + (crossing.Second + 1).ToString(CultureInfo.InvariantCulture) + ")",
                "Order the points around the outline (clockwise or counter-clockwise), without crossing edges.",
                crossing.First);
        }

        if (Math.Abs(SignedArea(result)) < minSegmentMetres * minSegmentMetres)
        {
            throw Invalid(parameterName, "is flat (all points on one line)", "Pass the corners of a real surface.");
        }

        return result;
    }

    /// <summary>Finds two non-adjacent edges of a closed polygon that cross or touch each other.</summary>
    /// <param name="points">Closed polygon without repeated closing point; edge <c>i</c> goes from point <c>i</c> to point <c>i + 1</c>.</param>
    /// <returns>The zero-based indices of the two edges, or null when the polygon is simple.</returns>
    public static (int First, int Second)? FindSelfCrossing(IReadOnlyList<Point2D> points)
    {
        if (points is null)
        {
            throw new ArgumentNullException(nameof(points));
        }

        for (int i = 0; i < points.Count; i++)
        {
            for (int j = i + 1; j < points.Count; j++)
            {
                bool adjacent = j == i + 1 || (i == 0 && j == points.Count - 1);
                if (!adjacent && SegmentsIntersect(points[i], points[(i + 1) % points.Count], points[j], points[(j + 1) % points.Count]))
                {
                    return (i, j);
                }
            }
        }

        return null;
    }

    /// <summary>Returns the signed area in square metres (positive when counter-clockwise).</summary>
    /// <param name="points">Closed outline without repeated closing point.</param>
    public static double SignedArea(IReadOnlyList<Point2D> points)
    {
        if (points is null)
        {
            throw new ArgumentNullException(nameof(points));
        }

        double twice = 0;
        for (int i = 0; i < points.Count; i++)
        {
            Point2D a = points[i];
            Point2D b = points[(i + 1) % points.Count];
            twice += (a.X * b.Y) - (b.X * a.Y);
        }

        return twice / 2;
    }

    private static bool SegmentsIntersect(Point2D a, Point2D b, Point2D c, Point2D d)
    {
        double d1 = Cross(c, d, a);
        double d2 = Cross(c, d, b);
        double d3 = Cross(a, b, c);
        double d4 = Cross(a, b, d);
        if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)))
        {
            return true;
        }

        return (d1 == 0 && OnSegment(c, d, a)) || (d2 == 0 && OnSegment(c, d, b)) || (d3 == 0 && OnSegment(a, b, c)) || (d4 == 0 && OnSegment(a, b, d));
    }

    private static double Cross(Point2D origin, Point2D a, Point2D b) =>
        ((a.X - origin.X) * (b.Y - origin.Y)) - ((a.Y - origin.Y) * (b.X - origin.X));

    private static bool OnSegment(Point2D a, Point2D b, Point2D p) =>
        p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X) && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);

    private static double Distance(Point2D a, Point2D b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static BimproxyException Invalid(string parameterName, string problem, string hint, int? index = null) =>
        new(
            ErrorCodes.InvalidArguments,
            "'" + parameterName + "' " + problem + ".",
            hint,
            index is { } i ? ErrorDetails.Technical(("pointIndex", i.ToString(CultureInfo.InvariantCulture))) : null);
}
