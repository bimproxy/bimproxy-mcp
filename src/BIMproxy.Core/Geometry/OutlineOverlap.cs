// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Geometry;

/// <summary>
/// Area shared by two closed outlines, for the checks that run before Revit: a sub-division must lie inside its host and
/// must not overlap another one. Outlines are polygons in metres (arcs already cut by <see cref="OutlineValidator.ToPolygon"/>),
/// simple, in either direction. Touching along an edge or at a point shares no area.
/// </summary>
public static class OutlineOverlap
{
    /// <summary>Overlap in square metres above which two outlines overlap (1 cm2).</summary>
    public const double ToleranceSquareMetres = 1e-4;

    // Cross products under this (m2, twice a triangle area) are collinear points.
    private const double Collinear = 1e-12;

    /// <summary>Gets the area in square metres that <paramref name="first"/> and <paramref name="second"/> have in common.</summary>
    public static double AreaSquareMetres(IReadOnlyList<Point2D> first, IReadOnlyList<Point2D> second)
    {
        if (first is null)
        {
            throw new ArgumentNullException(nameof(first));
        }

        if (second is null)
        {
            throw new ArgumentNullException(nameof(second));
        }

        if (first.Count < 3 || second.Count < 3)
        {
            return 0;
        }

        // The polygon with fewer corners is cut into triangles; the other is clipped by each of them.
        List<Point2D> triangulated = CounterClockwise(first.Count <= second.Count ? first : second);
        List<Point2D> clipped = CounterClockwise(first.Count <= second.Count ? second : first);
        Box clippedBox = Box.Of(clipped);
        if (!Box.Of(triangulated).Meets(clippedBox))
        {
            return 0;
        }

        double total = 0;
        foreach ((Point2D a, Point2D b, Point2D c) in Triangulate(triangulated))
        {
            if (Box.Of([a, b, c]).Meets(clippedBox))
            {
                total += ClippedArea(clipped, a, b, c);
            }
        }

        return total;
    }

    /// <summary>Returns whether the two outlines share more than <see cref="ToleranceSquareMetres"/>.</summary>
    public static bool Overlaps(IReadOnlyList<Point2D> first, IReadOnlyList<Point2D> second) =>
        AreaSquareMetres(first, second) > ToleranceSquareMetres;

    /// <summary>
    /// Gets the area of <paramref name="outline"/> that lies on the surface bounded by <paramref name="outer"/> and not in
    /// one of its <paramref name="holes"/> (the surface of a sub-division or of a host).
    /// </summary>
    public static double AreaOnSurface(IReadOnlyList<Point2D> outline, IReadOnlyList<Point2D> outer, IReadOnlyList<IReadOnlyList<Point2D>> holes)
    {
        if (holes is null)
        {
            throw new ArgumentNullException(nameof(holes));
        }

        double area = AreaSquareMetres(outline, outer);
        foreach (IReadOnlyList<Point2D> hole in holes)
        {
            area -= AreaSquareMetres(outline, hole);
        }

        return Math.Max(0, area);
    }

    private static double ClippedArea(List<Point2D> subject, Point2D a, Point2D b, Point2D c)
    {
        // Sutherland-Hodgman against a convex triangle: a concave subject gives coincident edges that add no area.
        List<Point2D> output = subject;
        Point2D[] corners = [a, b, c];
        for (int e = 0; e < 3 && output.Count > 0; e++)
        {
            Point2D from = corners[e];
            Point2D to = corners[(e + 1) % 3];
            var next = new List<Point2D>(output.Count + 2);
            for (int i = 0; i < output.Count; i++)
            {
                Point2D current = output[i];
                Point2D previous = output[(i + output.Count - 1) % output.Count];
                double sideCurrent = Cross(from, to, current);
                double sidePrevious = Cross(from, to, previous);
                if (sideCurrent >= 0)
                {
                    if (sidePrevious < 0)
                    {
                        next.Add(Intersection(previous, current, sidePrevious, sideCurrent));
                    }

                    next.Add(current);
                }
                else if (sidePrevious >= 0)
                {
                    next.Add(Intersection(previous, current, sidePrevious, sideCurrent));
                }
            }

            output = next;
        }

        return output.Count < 3 ? 0 : Math.Abs(OutlineValidator.SignedArea(output));
    }

    private static Point2D Intersection(Point2D from, Point2D to, double sideFrom, double sideTo)
    {
        double t = sideFrom / (sideFrom - sideTo);
        return new Point2D(from.X + (t * (to.X - from.X)), from.Y + (t * (to.Y - from.Y)));
    }

    // Ear clipping of a simple counter-clockwise polygon; collinear and repeated points are dropped.
    private static List<(Point2D A, Point2D B, Point2D C)> Triangulate(List<Point2D> polygon)
    {
        var remaining = new List<int>(polygon.Count);
        for (int i = 0; i < polygon.Count; i++)
        {
            remaining.Add(i);
        }

        var triangles = new List<(Point2D, Point2D, Point2D)>(polygon.Count);
        int position = 0;
        int misses = 0;
        while (remaining.Count > 3)
        {
            position %= remaining.Count;
            Point2D previous = polygon[remaining[(position + remaining.Count - 1) % remaining.Count]];
            Point2D current = polygon[remaining[position]];
            Point2D next = polygon[remaining[(position + 1) % remaining.Count]];
            double cross = Cross(previous, current, next);
            bool drop = Math.Abs(cross) <= Collinear;
            if (!drop && cross > 0 && !AnyInside(polygon, remaining, previous, current, next))
            {
                triangles.Add((previous, current, next));
                drop = true;
            }

            if (drop)
            {
                remaining.RemoveAt(position);
                misses = 0;
                position = Math.Max(0, position - 1);
                continue;
            }

            position++;
            if (++misses > remaining.Count)
            {
                // No ear left (a polygon that touches itself): the corner that bends least goes, the area is kept as it is.
                int least = 0;
                double smallest = double.MaxValue;
                for (int k = 0; k < remaining.Count; k++)
                {
                    double bend = Math.Abs(Cross(polygon[remaining[(k + remaining.Count - 1) % remaining.Count]], polygon[remaining[k]], polygon[remaining[(k + 1) % remaining.Count]]));
                    if (bend < smallest)
                    {
                        smallest = bend;
                        least = k;
                    }
                }

                remaining.RemoveAt(least);
                misses = 0;
            }
        }

        if (remaining.Count == 3 && Cross(polygon[remaining[0]], polygon[remaining[1]], polygon[remaining[2]]) > Collinear)
        {
            triangles.Add((polygon[remaining[0]], polygon[remaining[1]], polygon[remaining[2]]));
        }

        return triangles;
    }

    private static bool AnyInside(List<Point2D> polygon, List<int> remaining, Point2D a, Point2D b, Point2D c)
    {
        foreach (int index in remaining)
        {
            Point2D p = polygon[index];
            if (p.Equals(a) || p.Equals(b) || p.Equals(c))
            {
                continue;
            }

            if (Cross(a, b, p) > Collinear && Cross(b, c, p) > Collinear && Cross(c, a, p) > Collinear)
            {
                return true;
            }
        }

        return false;
    }

    private static List<Point2D> CounterClockwise(IReadOnlyList<Point2D> polygon)
    {
        var list = new List<Point2D>(polygon);
        if (OutlineValidator.SignedArea(list) < 0)
        {
            list.Reverse();
        }

        return list;
    }

    private static double Cross(Point2D origin, Point2D a, Point2D b) =>
        ((a.X - origin.X) * (b.Y - origin.Y)) - ((a.Y - origin.Y) * (b.X - origin.X));

    private readonly record struct Box(double MinX, double MinY, double MaxX, double MaxY)
    {
        public static Box Of(IReadOnlyList<Point2D> points)
        {
            double minX = double.MaxValue;
            double minY = double.MaxValue;
            double maxX = double.MinValue;
            double maxY = double.MinValue;
            foreach (Point2D p in points)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }

            return new Box(minX, minY, maxX, maxY);
        }

        public bool Meets(Box other) => MinX <= other.MaxX && other.MinX <= MaxX && MinY <= other.MaxY && other.MinY <= MaxY;
    }
}
