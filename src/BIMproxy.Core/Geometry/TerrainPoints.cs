// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Geometry;

/// <summary>A point of a terrain in metres, project frame.</summary>
/// <param name="X">X in metres</param>
/// <param name="Y">Y in metres</param>
/// <param name="Z">Elevation in metres</param>
public readonly record struct TerrainPoint(double X, double Y, double Z);

/// <summary>Validates the points that shape a toposolid before Revit sees them.</summary>
public static class TerrainPoints
{
    /// <summary>Fewest points of a toposolid.</summary>
    public const int MinPoints = 3;

    /// <summary>Most points of a toposolid.</summary>
    public const int MaxPoints = 5000;

    /// <summary>Distance in metres under which a point is on the outline, or two points are the same place in plan.</summary>
    public const double ToleranceMetres = 0.001;

    // Indexes named in a message; the rest is counted.
    private const int MaxIndexesListed = 20;

    /// <summary>
    /// Validates <paramref name="points"/> (<c>[x, y, z]</c>, metres): 3 to 5,000, finite, no two at the same place in plan,
    /// and, when <paramref name="outline"/> is given, every one on it or inside it.
    /// </summary>
    /// <param name="points">The points.</param>
    /// <param name="outline">The outline polygon in metres (arcs cut), or null to skip the containment check.</param>
    /// <param name="parameterName">JSON parameter name for error messages.</param>
    public static IReadOnlyList<TerrainPoint> Validate(IReadOnlyList<IReadOnlyList<double>>? points, IReadOnlyList<Point2D>? outline, string parameterName = "points")
    {
        if (points is null || points.Count < MinPoints || points.Count > MaxPoints)
        {
            throw Invalid(parameterName, "needs " + MinPoints.ToString(CultureInfo.InvariantCulture) + " to " + MaxPoints.ToString(CultureInfo.InvariantCulture) + " points", "Pass points [x, y, z] in metres, for example [[0,0,10],[20,0,10.8],[20,10,10.8],[0,10,10]].");
        }

        var result = new List<TerrainPoint>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            IReadOnlyList<double>? point = points[i];
            if (point is null || point.Count != 3 || !PlanarMath.IsFinite(point[0]) || !PlanarMath.IsFinite(point[1]) || !PlanarMath.IsFinite(point[2]))
            {
                throw Invalid(parameterName, "has a point that is not [x, y, z] with three finite numbers (points[" + i.ToString(CultureInfo.InvariantCulture) + "])", "Each point is [x, y, z] in metres, project frame.", i.ToString(CultureInfo.InvariantCulture));
            }

            result.Add(new TerrainPoint(point[0], point[1], point[2]));
        }

        ThrowIfSamePlace(result, parameterName);
        if (outline is not null)
        {
            ThrowIfOutside(result, outline, parameterName);
        }

        return result;
    }

    private static void ThrowIfSamePlace(List<TerrainPoint> points, string parameterName)
    {
        // Sorted by x so that only neighbours inside the tolerance are compared.
        var order = new List<int>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            order.Add(i);
        }

        order.Sort((a, b) => points[a].X.CompareTo(points[b].X));
        for (int i = 0; i < order.Count; i++)
        {
            for (int j = i + 1; j < order.Count && points[order[j]].X - points[order[i]].X < ToleranceMetres; j++)
            {
                TerrainPoint p = points[order[i]];
                TerrainPoint q = points[order[j]];
                if (Math.Abs(p.Y - q.Y) < ToleranceMetres)
                {
                    int first = Math.Min(order[i], order[j]);
                    int second = Math.Max(order[i], order[j]);
                    throw Invalid(
                        parameterName,
                        "has two points at the same place in plan (points[" + first.ToString(CultureInfo.InvariantCulture) + "] and points[" + second.ToString(CultureInfo.InvariantCulture) + "])",
                        "Keep one point per place: a terrain has one elevation at each [x, y].",
                        first.ToString(CultureInfo.InvariantCulture) + "," + second.ToString(CultureInfo.InvariantCulture));
                }
            }
        }
    }

    private static void ThrowIfOutside(List<TerrainPoint> points, IReadOnlyList<Point2D> outline, string parameterName)
    {
        var outside = new List<int>();
        for (int i = 0; i < points.Count; i++)
        {
            if (!OutlineContains(outline, new Point2D(points[i].X, points[i].Y)))
            {
                outside.Add(i);
            }
        }

        if (outside.Count == 0)
        {
            return;
        }

        var listed = new List<string>();
        for (int i = 0; i < outside.Count && i < MaxIndexesListed; i++)
        {
            listed.Add("points[" + outside[i].ToString(CultureInfo.InvariantCulture) + "]");
        }

        string indexes = string.Join(",", outside.GetRange(0, Math.Min(outside.Count, MaxIndexesListed)));
        throw Invalid(
            parameterName,
            "has " + outside.Count.ToString(CultureInfo.InvariantCulture) + " point(s) outside the outline: " + string.Join(", ", listed) + (outside.Count > MaxIndexesListed ? ", ..." : string.Empty),
            "Every point must lie inside the outline or on it; move them in or widen the outline.",
            indexes);
    }

    // On the outline (within the tolerance) or inside it.
    private static bool OutlineContains(IReadOnlyList<Point2D> polygon, Point2D p)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            Point2D a = polygon[i];
            Point2D b = polygon[j];
            if (DistanceToSegment(p, a, b) <= ToleranceMetres)
            {
                return true;
            }

            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < ((b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y)) + a.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private static double DistanceToSegment(Point2D p, Point2D a, Point2D b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lengthSquared = (dx * dx) + (dy * dy);
        double t = lengthSquared == 0 ? 0 : Math.Max(0, Math.Min(1, (((p.X - a.X) * dx) + ((p.Y - a.Y) * dy)) / lengthSquared));
        double ex = p.X - (a.X + (t * dx));
        double ey = p.Y - (a.Y + (t * dy));
        return Math.Sqrt((ex * ex) + (ey * ey));
    }

    private static BimproxyException Invalid(string parameterName, string problem, string hint, string? indexes = null) =>
        new(
            ErrorCodes.InvalidArguments,
            "'" + parameterName + "' " + problem + ".",
            hint,
            indexes is null ? null : ErrorDetails.Technical(("pointIndexes", indexes)));
}
