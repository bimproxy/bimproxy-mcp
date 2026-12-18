// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Geometry;

/// <summary>A 2D point in metres.</summary>
/// <param name="X">X in metres</param>
/// <param name="Y">Y in metres</param>
public readonly record struct Point2D(double X, double Y);

/// <summary>One edge of an outline loop: a straight line from start to end, or the arc between them.</summary>
/// <param name="Start">Start point in metres</param>
/// <param name="End">End point in metres</param>
/// <param name="Arc">The arc from start to end, or null for a straight edge</param>
public sealed record OutlineEdge(Point2D Start, Point2D End, Arc2D? Arc = null);

/// <summary>
/// Validates a closed 2D outline (floor, ceiling or roof footprint) before Revit sees it: 3 to 200 points, finite
/// values, no segment shorter than Revit's tolerance, not self-intersecting, not flat. Edges may be arcs, and the
/// element may have holes.
/// </summary>
public static class OutlineValidator
{
    /// <summary>Maximum number of points of one outline.</summary>
    public const int MaxPoints = 200;

    /// <summary>Maximum number of arcs of one loop.</summary>
    public const int MaxArcs = 100;

    /// <summary>Maximum number of holes of one element.</summary>
    public const int MaxHoles = 20;

    /// <summary>Largest distance in metres between an arc and the chords that stand for it in the checks.</summary>
    public const double ChordErrorMetres = 0.001;

    // Bounds the quadratic crossing check.
    private const int MaxTessellatedVertices = 20000;

    /// <summary>Validates an outline and returns its points without a repeated closing point.</summary>
    /// <param name="points">Points <c>[x, y]</c> in metres; the outline is closed implicitly (last point back to the first).</param>
    /// <param name="minSegmentMetres">Shortest segment accepted (Revit's short curve tolerance in metres).</param>
    /// <param name="parameterName">JSON parameter name for error messages.</param>
    public static IReadOnlyList<Point2D> Validate(IReadOnlyList<IReadOnlyList<double>>? points, double minSegmentMetres, string parameterName = "outline")
    {
        List<Point2D> result = ReadPoints(points, minSegmentMetres, parameterName, minPoints: 3);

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

    /// <summary>
    /// Validates one closed loop whose edges may be arcs (the <c>arcs</c> convention of walls: segment 1 runs from the first
    /// point to the second, the last one closes the loop) and returns its edges. A circle is two points and two arcs. The loop
    /// is checked not flat and not self-crossing on a tessellation of each arc (chord error <see cref="ChordErrorMetres"/>,
    /// for the check only: the edges keep the true arcs).
    /// </summary>
    /// <param name="points">Points <c>[x, y]</c> in metres.</param>
    /// <param name="arcs">Arcs by segment number, or null.</param>
    /// <param name="minSegmentMetres">Shortest segment accepted (Revit's short curve tolerance in metres).</param>
    /// <param name="parameterName">JSON parameter name for error messages.</param>
    public static IReadOnlyList<OutlineEdge> ValidateLoop(
        IReadOnlyList<IReadOnlyList<double>>? points,
        IReadOnlyList<WallArcInput>? arcs,
        double minSegmentMetres,
        string parameterName = "outline")
    {
        List<Point2D> corners = ReadPoints(points, minSegmentMetres, parameterName, minPoints: arcs is { Count: >= 2 } ? 2 : 3);
        Dictionary<int, Point2D> through = ReadArcs(arcs, corners.Count, parameterName);
        if (corners.Count < 3 && !(through.ContainsKey(1) && through.ContainsKey(2)))
        {
            throw Invalid(parameterName, "needs at least 3 distinct points (2 when both edges are arcs: a circle)", "Pass the corners in order, for example [[0,0],[10,0],[10,8],[0,8]].");
        }

        var edges = new List<OutlineEdge>(corners.Count);
        for (int i = 0; i < corners.Count; i++)
        {
            Arc2D? arc = through.TryGetValue(i + 1, out Point2D via)
                ? ArcOf(corners[i], via, corners[(i + 1) % corners.Count], i + 1, parameterName)
                : null;
            edges.Add(new OutlineEdge(corners[i], corners[(i + 1) % corners.Count], arc));
        }

        (List<Point2D> polygon, List<int> edgeOfVertex) = Tessellate(edges, parameterName);
        ThrowIfSelfCrossing(polygon, edgeOfVertex, parameterName);
        if (Math.Abs(SignedArea(polygon)) < minSegmentMetres * minSegmentMetres)
        {
            throw Invalid(parameterName, "is flat (all points on one line)", "Pass the corners of a real surface.");
        }

        return edges;
    }

    /// <summary>
    /// Validates an open chain of 2 to 200 points whose segments may be arcs (segment 1 runs from the first point to the second):
    /// finite values, no segment shorter than the tolerance, not closed, not self-crossing on a tessellation of each arc.
    /// </summary>
    /// <param name="points">Points <c>[a, b]</c> in metres.</param>
    /// <param name="arcs">Arcs by segment number, or null.</param>
    /// <param name="minSegmentMetres">Shortest segment accepted (Revit's short curve tolerance in metres).</param>
    /// <param name="parameterName">JSON parameter name for error messages.</param>
    public static IReadOnlyList<OutlineEdge> ValidateChain(
        IReadOnlyList<IReadOnlyList<double>>? points,
        IReadOnlyList<WallArcInput>? arcs,
        double minSegmentMetres,
        string parameterName = "profile")
    {
        if (points is null || points.Count < 2)
        {
            throw Invalid(parameterName, "needs at least 2 points", "Pass the points in order, for example [[0,3],[6,0],[12,3]].");
        }

        if (points.Count > MaxPoints)
        {
            throw Invalid(parameterName, "has more than 200 points", "Simplify the profile.");
        }

        var corners = new List<Point2D>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            IReadOnlyList<double>? point = points[i];
            if (point is null || point.Count != 2 || !PlanarMath.IsFinite(point[0]) || !PlanarMath.IsFinite(point[1]))
            {
                throw Invalid(parameterName, "has a point that is not [along, up] with two finite numbers", "Each point is [along, up] in metres.", i);
            }

            corners.Add(new Point2D(point[0], point[1]));
        }

        for (int i = 0; i + 1 < corners.Count; i++)
        {
            if (PlanarMath.Distance(corners[i], corners[i + 1]) < minSegmentMetres)
            {
                throw Invalid(parameterName, "has two consecutive points too close to each other", "Remove duplicate points; every segment must be longer than a few millimetres.", i);
            }
        }

        if (corners.Count > 2 && PlanarMath.Distance(corners[0], corners[corners.Count - 1]) < minSegmentMetres)
        {
            throw Invalid(parameterName, "is closed (its last point is its first)", "An extrusion roof takes an open profile: drop the closing point.");
        }

        Dictionary<int, Point2D> through = ReadArcs(arcs, corners.Count - 1, parameterName);
        var edges = new List<OutlineEdge>(corners.Count - 1);
        for (int i = 0; i + 1 < corners.Count; i++)
        {
            Arc2D? arc = through.TryGetValue(i + 1, out Point2D via) ? ArcOf(corners[i], via, corners[i + 1], i + 1, parameterName) : null;
            edges.Add(new OutlineEdge(corners[i], corners[i + 1], arc));
        }

        (List<Point2D> polyline, List<int> owner) = Tessellate(edges, parameterName);
        polyline.Add(corners[corners.Count - 1]);
        for (int i = 0; i + 1 < polyline.Count; i++)
        {
            for (int j = i + 2; j + 1 < polyline.Count; j++)
            {
                if (SegmentsIntersect(polyline[i], polyline[i + 1], polyline[j], polyline[j + 1]))
                {
                    throw Invalid(
                        parameterName,
                        "crosses itself (segment " + (owner[i] + 1).ToString(CultureInfo.InvariantCulture) + " crosses segment " + (owner[j] + 1).ToString(CultureInfo.InvariantCulture) + ")",
                        "Order the points along the profile, without crossing segments.",
                        segment: owner[i] + 1);
                }
            }
        }

        return edges;
    }

    /// <summary>Gets the polygon that follows <paramref name="edges"/>, each arc cut so that no chord is more than <see cref="ChordErrorMetres"/> from it.</summary>
    public static IReadOnlyList<Point2D> ToPolygon(IReadOnlyList<OutlineEdge> edges) => Tessellate(edges, "outline").Polygon;

    /// <summary>Gets the length of the loop in metres (true arc lengths).</summary>
    public static double PerimeterMetres(IReadOnlyList<OutlineEdge> edges)
    {
        if (edges is null)
        {
            throw new ArgumentNullException(nameof(edges));
        }

        double total = 0;
        foreach (OutlineEdge edge in edges)
        {
            total += edge.Arc is { } arc ? arc.LengthMetres : PlanarMath.Distance(edge.Start, edge.End);
        }

        return total;
    }

    /// <summary>
    /// Checks that every hole lies inside the outer loop and that no two holes meet. Loops are polygons (arcs tessellated); a
    /// hole closer than <paramref name="clearanceMetres"/> to the outer loop or to another hole is refused.
    /// </summary>
    public static void ValidateHoles(IReadOnlyList<Point2D> outer, IReadOnlyList<IReadOnlyList<Point2D>> holes, double clearanceMetres, string parameterName = "holes")
    {
        if (outer is null)
        {
            throw new ArgumentNullException(nameof(outer));
        }

        if (holes is null)
        {
            throw new ArgumentNullException(nameof(holes));
        }

        for (int i = 0; i < holes.Count; i++)
        {
            string number = (i + 1).ToString(CultureInfo.InvariantCulture);
            if (MinimumDistance(outer, holes[i], clearanceMetres) < clearanceMetres)
            {
                throw Invalid(parameterName, "has a hole (number " + number + ") that touches or crosses the outer outline", "Keep every hole inside the outer outline, away from its edges.", i);
            }

            if (!Contains(outer, holes[i][0]))
            {
                throw Invalid(parameterName, "has a hole (number " + number + ") outside the outer outline", "Keep every hole inside the outer outline.", i);
            }

            for (int j = 0; j < i; j++)
            {
                if (MinimumDistance(holes[j], holes[i], clearanceMetres) < clearanceMetres || Contains(holes[j], holes[i][0]) || Contains(holes[i], holes[j][0]))
                {
                    throw Invalid(
                        parameterName,
                        "has two holes that touch or overlap (numbers " + (j + 1).ToString(CultureInfo.InvariantCulture) + " and " + number + ")",
                        "Leave a gap between holes, or merge them into one outline.",
                        i);
                }
            }
        }
    }

    /// <summary>
    /// Throws when <paramref name="polygon"/> crosses itself; <paramref name="edgeOfVertex"/> gives the 0-based number of the
    /// edge each segment (the one that starts at a vertex) belongs to.
    /// </summary>
    public static void ThrowIfSelfCrossing(IReadOnlyList<Point2D> polygon, IReadOnlyList<int> edgeOfVertex, string parameterName = "outline")
    {
        if (FindSelfCrossing(polygon) is { } crossing)
        {
            int first = edgeOfVertex[crossing.First];
            int second = edgeOfVertex[crossing.Second];
            throw Invalid(
                parameterName,
                "crosses itself (edge " + (first + 1).ToString(CultureInfo.InvariantCulture) + " crosses edge " + (second + 1).ToString(CultureInfo.InvariantCulture) + ")",
                "Order the points around the outline (clockwise or counter-clockwise), without crossing edges; an arc must not run into another edge.",
                first);
        }
    }

    /// <summary>Finds two non-adjacent edges of a closed polygon that cross or touch each other.</summary>
    /// <param name="points">
    /// Closed polygon without repeated closing point; edge <c>i</c> goes from point <c>i</c> to point <c>i + 1</c>.
    /// </param>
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

    private static List<Point2D> ReadPoints(IReadOnlyList<IReadOnlyList<double>>? points, double minSegmentMetres, string parameterName, int minPoints)
    {
        if (points is null || points.Count < minPoints)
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
            if (point is null || point.Count != 2 || !PlanarMath.IsFinite(point[0]) || !PlanarMath.IsFinite(point[1]))
            {
                throw Invalid(parameterName, "has a point that is not [x, y] with two finite numbers", "Each point is [x, y] in metres.", i);
            }

            result.Add(new Point2D(point[0], point[1]));
        }

        // A closing point equal to the first is removed.
        if (PlanarMath.Distance(result[0], result[result.Count - 1]) < minSegmentMetres)
        {
            result.RemoveAt(result.Count - 1);
        }

        if (result.Count < minPoints)
        {
            throw Invalid(parameterName, "needs at least 3 distinct points", "Pass the corners in order, for example [[0,0],[10,0],[10,8],[0,8]].");
        }

        for (int i = 0; i < result.Count; i++)
        {
            if (PlanarMath.Distance(result[i], result[(i + 1) % result.Count]) < minSegmentMetres)
            {
                throw Invalid(parameterName, "has two consecutive points too close to each other", "Remove duplicate points; every edge must be longer than a few millimetres.", i);
            }
        }

        return result;
    }

    private static Dictionary<int, Point2D> ReadArcs(IReadOnlyList<WallArcInput>? arcs, int segmentCount, string parameterName)
    {
        var through = new Dictionary<int, Point2D>();
        if (arcs is null)
        {
            return through;
        }

        if (arcs.Count > MaxArcs)
        {
            throw Invalid(parameterName, "has more than " + MaxArcs.ToString(CultureInfo.InvariantCulture) + " arcs", "Split the element, or simplify the outline.");
        }

        foreach (WallArcInput arc in arcs)
        {
            if (arc?.Through is null)
            {
                throw Invalid(parameterName, "has an arc without 'segment' and 'through'", "For example {\"segment\": 2, \"through\": [12.5, 3]}.");
            }

            string number = arc.Segment.ToString(CultureInfo.InvariantCulture);
            if (arc.Segment < 1 || arc.Segment > segmentCount)
            {
                throw Invalid(
                    parameterName,
                    "has an arc on segment " + number + ", but the loop has " + segmentCount.ToString(CultureInfo.InvariantCulture) + " segment(s)",
                    "Segments are numbered from 1: the first goes from the first point to the second; the last one closes the loop.",
                    segment: arc.Segment);
            }

            if (!PlanarMath.IsFinite(arc.Through.X) || !PlanarMath.IsFinite(arc.Through.Y))
            {
                throw Invalid(parameterName, "has an arc whose 'through' on segment " + number + " is not a finite point", "Give 'through' as [x, y] in metres.", segment: arc.Segment);
            }

            if (through.ContainsKey(arc.Segment))
            {
                throw Invalid(parameterName, "has two arcs on segment " + number, "Give one 'through' point per segment.", segment: arc.Segment);
            }

            through[arc.Segment] = new Point2D(arc.Through.X, arc.Through.Y);
        }

        return through;
    }

    private static Arc2D ArcOf(Point2D start, Point2D via, Point2D end, int segment, string parameterName)
    {
        string number = segment.ToString(CultureInfo.InvariantCulture);
        if (ArcMath.TryThroughPoints((start.X, start.Y), (via.X, via.Y), (end.X, end.Y), out Arc2D arc, out ArcFailure failure))
        {
            return arc;
        }

        throw failure == ArcFailure.CoincidentPoints
            ? Invalid(parameterName, "has an arc whose 'through' on segment " + number + " is on one of its ends", "Give a point of the arc between the two ends, away from both.", segment: segment)
            : Invalid(
                parameterName,
                "has an arc whose 'through' on segment " + number + " is on the line between its ends: that is not an arc",
                "Leave the segment out of 'arcs', or move 'through' off the line between the two ends.",
                segment: segment);
    }

    // The polygon of a loop and, for each vertex, the 0-based edge it starts.
    private static (List<Point2D> Polygon, List<int> EdgeOfVertex) Tessellate(IReadOnlyList<OutlineEdge> edges, string parameterName)
    {
        var polygon = new List<Point2D>(edges.Count);
        var owner = new List<int>(edges.Count);
        for (int e = 0; e < edges.Count; e++)
        {
            polygon.Add(edges[e].Start);
            owner.Add(e);
            if (edges[e].Arc is not { } arc)
            {
                continue;
            }

            // The angle step keeps the sagitta of each chord under the chord error; a tiny radius is cut every quarter turn at most.
            double step = arc.Radius <= ChordErrorMetres ? Math.PI / 2 : Math.Min(Math.PI / 2, 2 * Math.Acos(1 - (ChordErrorMetres / arc.Radius)));
            double sweep = arc.SweepDegrees * Math.PI / 180;
            int pieces = (int)Math.Ceiling(Math.Abs(sweep) / step);
            if (polygon.Count + pieces > MaxTessellatedVertices)
            {
                throw Invalid(parameterName, "has too many curved edges to check", "Use fewer or smaller arcs, or split the element.");
            }

            double from = arc.StartAngleDegrees * Math.PI / 180;
            for (int k = 1; k < pieces; k++)
            {
                double angle = from + (sweep * k / pieces);
                polygon.Add(new Point2D(arc.CenterX + (arc.Radius * Math.Cos(angle)), arc.CenterY + (arc.Radius * Math.Sin(angle))));
                owner.Add(e);
            }
        }

        return (polygon, owner);
    }

    // Smallest distance between two polygons; any value of at least `stopAt` when they are farther apart than that.
    private static double MinimumDistance(IReadOnlyList<Point2D> a, IReadOnlyList<Point2D> b, double stopAt)
    {
        double best = double.MaxValue;
        for (int i = 0; i < a.Count; i++)
        {
            Point2D a1 = a[i];
            Point2D a2 = a[(i + 1) % a.Count];
            for (int j = 0; j < b.Count; j++)
            {
                Point2D b1 = b[j];
                Point2D b2 = b[(j + 1) % b.Count];
                if (BoxesApart(a1, a2, b1, b2, stopAt))
                {
                    continue;
                }

                best = Math.Min(best, SegmentDistance(a1, a2, b1, b2));
                if (best == 0)
                {
                    return 0;
                }
            }
        }

        return best;
    }

    private static bool BoxesApart(Point2D a1, Point2D a2, Point2D b1, Point2D b2, double margin) =>
        Math.Max(a1.X, a2.X) + margin < Math.Min(b1.X, b2.X)
        || Math.Max(b1.X, b2.X) + margin < Math.Min(a1.X, a2.X)
        || Math.Max(a1.Y, a2.Y) + margin < Math.Min(b1.Y, b2.Y)
        || Math.Max(b1.Y, b2.Y) + margin < Math.Min(a1.Y, a2.Y);

    private static double SegmentDistance(Point2D a, Point2D b, Point2D c, Point2D d) =>
        SegmentsIntersect(a, b, c, d)
            ? 0
            : Math.Min(Math.Min(PointToSegment(a, c, d), PointToSegment(b, c, d)), Math.Min(PointToSegment(c, a, b), PointToSegment(d, a, b)));

    private static double PointToSegment(Point2D p, Point2D a, Point2D b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lengthSquared = (dx * dx) + (dy * dy);
        double t = lengthSquared == 0 ? 0 : Math.Max(0, Math.Min(1, (((p.X - a.X) * dx) + ((p.Y - a.Y) * dy)) / lengthSquared));
        return PlanarMath.Distance(p, new Point2D(a.X + (t * dx), a.Y + (t * dy)));
    }

    // Ray casting; the point is not on the polygon (the caller has checked the distance).
    private static bool Contains(IReadOnlyList<Point2D> polygon, Point2D p)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            Point2D a = polygon[i];
            Point2D b = polygon[j];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < ((b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y)) + a.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private static bool SegmentsIntersect(Point2D a, Point2D b, Point2D c, Point2D d)
    {
        if (BoxesApart(a, b, c, d, 0))
        {
            return false;
        }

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

    private static BimproxyException Invalid(string parameterName, string problem, string hint, int? index = null, int? segment = null) =>
        new(
            ErrorCodes.InvalidArguments,
            "'" + parameterName + "' " + problem + ".",
            hint,
            segment is { } s
                ? ErrorDetails.Technical(("segment", s.ToString(CultureInfo.InvariantCulture)))
                : index is { } i ? ErrorDetails.Technical(("pointIndex", i.ToString(CultureInfo.InvariantCulture))) : null);
}
