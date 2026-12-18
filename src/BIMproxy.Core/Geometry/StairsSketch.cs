// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Geometry;

/// <summary>A sketched stairs run checked before Revit sees it: boundaries, risers from the left to the right, and the walking line.</summary>
/// <param name="Left">Left boundary, walking up, in metres</param>
/// <param name="Right">Right boundary, walking up, in metres</param>
/// <param name="Risers">Riser lines, each from the left boundary to the right one, bottom first</param>
/// <param name="Path">Walking line through the middle of every riser, collinear points removed</param>
public sealed record SketchedRunLayout(
    IReadOnlyList<Point2D> Left,
    IReadOnlyList<Point2D> Right,
    IReadOnlyList<(Point2D Left, Point2D Right)> Risers,
    IReadOnlyList<Point2D> Path);

/// <summary>Rules of the sketched runs of <c>create_stairs</c>.</summary>
public static class StairsSketch
{
    /// <summary>Most points of a boundary.</summary>
    public const int MaxBoundaryPoints = 50;

    /// <summary>Most riser lines of a run.</summary>
    public const int MaxRisers = 200;

    private const double MinSegment = 0.01;
    private const double OnBoundary = 0.01;
    private const double MinWidth = 0.1;
    private const double Collinear = 1e-6;

    /// <summary>Checks one run.</summary>
    /// <param name="left">Left boundary points [x, y]</param>
    /// <param name="right">Right boundary points [x, y]</param>
    /// <param name="risers">Riser lines [[x1, y1], [x2, y2]]</param>
    /// <param name="index">Zero-based position of the run in the request, for the messages</param>
    public static SketchedRunLayout Check(
        IReadOnlyList<IReadOnlyList<double>>? left,
        IReadOnlyList<IReadOnlyList<double>>? right,
        IReadOnlyList<IReadOnlyList<IReadOnlyList<double>>>? risers,
        int index)
    {
        string where = "Sketched run " + (index + 1).ToString(CultureInfo.InvariantCulture) + ": ";
        Point2D[] leftPoints = Polyline(left, "left", where);
        Point2D[] rightPoints = Polyline(right, "right", where);
        if (risers is null || risers.Count < 2 || risers.Count > MaxRisers)
        {
            throw Refusal(where + "'risers' must hold 2 to 200 riser lines.", "Pass one line [[x1, y1], [x2, y2]] per riser, bottom first.");
        }

        if (Gap(leftPoints, rightPoints) < MinWidth)
        {
            throw Refusal(where + "the left and right boundaries touch or are closer than 0.1 m.", "Keep the boundaries one run width apart.");
        }

        var lines = new List<(Point2D, Point2D)>(risers.Count);
        double previous = double.NegativeInfinity;
        for (int i = 0; i < risers.Count; i++)
        {
            IReadOnlyList<IReadOnlyList<double>>? line = risers[i];
            if (line is not { Count: 2 })
            {
                throw Refusal(where + "riser " + (i + 1).ToString(CultureInfo.InvariantCulture) + " must be [[x1, y1], [x2, y2]].", "Pass two points per riser line.");
            }

            Point2D a = Point(line[0], "a riser point", where);
            Point2D b = Point(line[1], "a riser point", where);
            if (PlanarMath.Distance(a, b) < MinSegment)
            {
                throw Refusal(where + "riser " + (i + 1).ToString(CultureInfo.InvariantCulture) + " is too short.", "A riser line runs across the width of the run.");
            }

            (Point2D onLeft, Point2D onRight) = Distance(a, leftPoints) <= OnBoundary && Distance(b, rightPoints) <= OnBoundary
                ? (a, b)
                : Distance(b, leftPoints) <= OnBoundary && Distance(a, rightPoints) <= OnBoundary
                    ? (b, a)
                    : throw Refusal(
                        where + "riser " + (i + 1).ToString(CultureInfo.InvariantCulture) + " does not join the left boundary to the right one.",
                        "Both ends of a riser line must lie on the boundaries, one on each side.");

            double along = Along(onLeft, leftPoints);
            if (along <= previous + MinSegment)
            {
                throw Refusal(where + "riser " + (i + 1).ToString(CultureInfo.InvariantCulture) + " is not above the previous one.", "List the risers bottom first, in the walking direction.");
            }

            previous = along;
            lines.Add((onLeft, onRight));
        }

        var middles = new List<Point2D>(lines.Count);
        foreach ((Point2D a, Point2D b) in lines)
        {
            middles.Add(new Point2D((a.X + b.X) / 2, (a.Y + b.Y) / 2));
        }

        return new SketchedRunLayout(leftPoints, rightPoints, lines, Simplify(middles));
    }

    private static Point2D[] Polyline(IReadOnlyList<IReadOnlyList<double>>? points, string name, string where)
    {
        if (points is null || points.Count < 2 || points.Count > MaxBoundaryPoints)
        {
            throw Refusal(where + "'" + name + "' must hold 2 to 50 points.", "Pass the boundary as [[x, y], ...] in metres, walking up.");
        }

        var result = new Point2D[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            result[i] = Point(points[i], "a point of '" + name + "'", where);
            if (i > 0 && PlanarMath.Distance(result[i - 1], result[i]) < MinSegment)
            {
                throw Refusal(where + "two consecutive points of '" + name + "' are closer than 1 cm.", "Pass distinct points.");
            }
        }

        return result;
    }

    private static Point2D Point(IReadOnlyList<double>? point, string what, string where)
    {
        if (point is not { Count: 2 } || !PlanarMath.IsFinite(point[0]) || !PlanarMath.IsFinite(point[1]) || Math.Abs(point[0]) > 100_000 || Math.Abs(point[1]) > 100_000)
        {
            throw Refusal(where + what + " must be [x, y] in metres.", "Pass two finite numbers, for example [2, 3].");
        }

        return new Point2D(point[0], point[1]);
    }

    private static List<Point2D> Simplify(List<Point2D> points)
    {
        var result = new List<Point2D> { points[0] };
        for (int i = 1; i < points.Count - 1; i++)
        {
            Point2D a = result[^1];
            Point2D b = points[i];
            Point2D c = points[i + 1];
            double cross = ((b.X - a.X) * (c.Y - b.Y)) - ((b.Y - a.Y) * (c.X - b.X));
            if (Math.Abs(cross) > Collinear)
            {
                result.Add(b);
            }
        }

        result.Add(points[^1]);
        return result;
    }

    private static double Gap(Point2D[] a, Point2D[] b)
    {
        double best = double.MaxValue;
        foreach (Point2D p in a)
        {
            best = Math.Min(best, Distance(p, b));
        }

        foreach (Point2D p in b)
        {
            best = Math.Min(best, Distance(p, a));
        }

        return best;
    }

    private static double Distance(Point2D point, Point2D[] line)
    {
        double best = double.MaxValue;
        for (int i = 0; i + 1 < line.Length; i++)
        {
            best = Math.Min(best, PlanarMath.Distance(point, Closest(point, line[i], line[i + 1]).Point));
        }

        return best;
    }

    // Distance of the point's projection from the start of the polyline, along it.
    private static double Along(Point2D point, Point2D[] line)
    {
        double bestDistance = double.MaxValue;
        double result = 0;
        double travelled = 0;
        for (int i = 0; i + 1 < line.Length; i++)
        {
            (Point2D closest, double t) = Closest(point, line[i], line[i + 1]);
            double distance = PlanarMath.Distance(point, closest);
            double length = PlanarMath.Distance(line[i], line[i + 1]);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                result = travelled + (t * length);
            }

            travelled += length;
        }

        return result;
    }

    private static (Point2D Point, double T) Closest(Point2D point, Point2D a, Point2D b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double t = Math.Max(0, Math.Min(1, (((point.X - a.X) * dx) + ((point.Y - a.Y) * dy)) / ((dx * dx) + (dy * dy))));
        return (new Point2D(a.X + (t * dx), a.Y + (t * dy)), t);
    }

    private static BimproxyException Refusal(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
