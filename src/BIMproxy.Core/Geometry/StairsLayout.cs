// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Geometry;

/// <summary>One straight run of a stairs layout: location line (centre) and number of risers.</summary>
/// <param name="Start">Start of the location line, in metres</param>
/// <param name="End">End of the location line, in metres</param>
/// <param name="Risers">Risers of the run</param>
public readonly record struct StairsRunLayout(Point2D Start, Point2D End, int Risers);

/// <summary>
/// Lays out simple stairs before Revit sees them: one straight run along two points, an L-shaped stairs along
/// three points with a square landing at the corner, or a U-shaped stairs along four points with a landing across
/// both legs.
/// </summary>
public static class StairsLayout
{
    private const double Epsilon = 1e-6;
    private const double MaxAngleErrorDegrees = 1;

    /// <summary>Lays out the runs.</summary>
    /// <param name="path">2, 3 or 4 points [x, y] in metres</param>
    /// <param name="risers">Total number of risers (from the height and the maximum riser height)</param>
    /// <param name="treadDepth">Tread depth in metres</param>
    /// <param name="width">Run width in metres</param>
    /// <returns>One run for a straight path, two for an L-shaped or U-shaped path</returns>
    public static IReadOnlyList<StairsRunLayout> Layout(IReadOnlyList<IReadOnlyList<double>>? path, int risers, double treadDepth, double width)
    {
        if (risers < 2 || treadDepth <= 0 || width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(risers), "Risers, tread depth and width must be positive.");
        }

        Point2D[] points = Read(path);
        if (points.Length == 2)
        {
            return [Straight(points[0], points[1], risers, treadDepth)];
        }

        if (points.Length == 4)
        {
            return UShaped(points, risers, treadDepth, width);
        }

        return LShaped(points[0], points[1], points[2], risers, treadDepth, width);
    }

    /// <summary>Corners of the landing of a U-shaped stairs, in order, or null for another path.</summary>
    /// <param name="path">The 4 points of the path</param>
    /// <param name="width">Run width in metres</param>
    public static IReadOnlyList<Point2D>? UShapedLanding(IReadOnlyList<IReadOnlyList<double>>? path, double width)
    {
        if (path is not { Count: 4 })
        {
            return null;
        }

        Point2D[] p = Read(path);
        (Point2D first, Point2D side) = UDirections(p);
        double half = width / 2;
        Point2D end1 = Along(p[1], first, -half);
        double gap = PlanarMath.Distance(p[1], p[2]);
        Point2D c1 = Along(end1, side, -half);
        Point2D c2 = Along(end1, side, gap + half);
        return [c1, c2, Along(c2, first, width), Along(c1, first, width)];
    }

    private static StairsRunLayout Straight(Point2D start, Point2D end, int risers, double tread)
    {
        double available = PlanarMath.Distance(start, end);
        double needed = (risers - 1) * tread;
        if (available + Epsilon < needed)
        {
            throw TooShort(needed, available, "the path");
        }

        Point2D direction = Unit(start, end);
        return new StairsRunLayout(start, Along(start, direction, needed), risers);
    }

    private static List<StairsRunLayout> LShaped(Point2D start, Point2D corner, Point2D end, int risers, double tread, double width)
    {
        Point2D first = Unit(start, corner);
        Point2D second = Unit(corner, end);
        double angle = Math.Abs(Math.Acos(Math.Max(-1, Math.Min(1, (first.X * second.X) + (first.Y * second.Y)))) * 180 / Math.PI);
        if (Math.Abs(angle - 90) > MaxAngleErrorDegrees)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The two legs of an L-shaped stairs must be at right angles.",
                "Pass 3 points whose legs are perpendicular, for example [[0,0],[4,0],[4,3]].");
        }

        double half = width / 2;
        double available1 = PlanarMath.Distance(start, corner) - half;
        double available2 = PlanarMath.Distance(corner, end) - half;
        int risers1 = Math.Min((int)Math.Floor((available1 / tread) + Epsilon) + 1, risers - 2);
        int risers2 = risers - risers1;
        if (risers1 < 2 || ((risers2 - 1) * tread) > available2 + Epsilon)
        {
            double needed = ((risers - 2) * tread) + width;
            throw TooShort(needed, available1 + available2 + width, "the two legs together");
        }

        Point2D end1 = Along(corner, first, -half);
        Point2D start1 = Along(end1, first, -(risers1 - 1) * tread);
        Point2D start2 = Along(corner, second, half);
        Point2D end2 = Along(start2, second, (risers2 - 1) * tread);
        return [new StairsRunLayout(start1, end1, risers1), new StairsRunLayout(start2, end2, risers2)];
    }

    private static List<StairsRunLayout> UShaped(Point2D[] p, int risers, double tread, double width)
    {
        (Point2D first, Point2D side) = UDirections(p);
        double half = width / 2;
        double gap = PlanarMath.Distance(p[1], p[2]);
        if (gap + Epsilon < width)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The two legs of a U-shaped stairs are closer than the run width.",
                string.Format(CultureInfo.InvariantCulture, "Keep the legs at least {0:0.00} m apart (centre line to centre line).", width));
        }

        double available1 = PlanarMath.Distance(p[0], p[1]) - half;
        double available2 = PlanarMath.Distance(p[2], p[3]) - half;
        int risers1 = Math.Min((int)Math.Floor((available1 / tread) + Epsilon) + 1, risers - 2);
        int risers2 = risers - risers1;
        if (risers1 < 2 || ((risers2 - 1) * tread) > available2 + Epsilon)
        {
            double needed = ((risers - 2) * tread) + width;
            throw TooShort(needed, available1 + available2 + width, "the two legs together");
        }

        Point2D end1 = Along(p[1], first, -half);
        Point2D start1 = Along(end1, first, -(risers1 - 1) * tread);
        Point2D start2 = Along(end1, side, gap);
        Point2D end2 = Along(start2, first, -(risers2 - 1) * tread);
        return [new StairsRunLayout(start1, end1, risers1), new StairsRunLayout(start2, end2, risers2)];
    }

    // Walking direction of the first leg and direction from the first leg to the second.
    private static (Point2D First, Point2D Side) UDirections(Point2D[] p)
    {
        Point2D first = Unit(p[0], p[1]);
        Point2D side = Unit(p[1], p[2]);
        Point2D back = Unit(p[2], p[3]);
        double perpendicular = Math.Abs((first.X * side.X) + (first.Y * side.Y));
        double antiparallel = (first.X * back.X) + (first.Y * back.Y);
        double limit = Math.Sin(MaxAngleErrorDegrees * Math.PI / 180);
        if (perpendicular > limit || antiparallel > -Math.Cos(MaxAngleErrorDegrees * Math.PI / 180))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A U-shaped stairs needs a second leg at right angles to the first, and a third leg going back parallel to it.",
                "Pass 4 points such as [[0,0],[4,0],[4,2],[0,2]].");
        }

        return (first, side);
    }

    private static Point2D[] Read(IReadOnlyList<IReadOnlyList<double>>? path)
    {
        if (path is null || path.Count is < 2 or > 4)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'path' must have 2 points (straight stairs), 3 (L-shaped) or 4 (U-shaped).",
                "Pass for example [[0,0],[5,0]], [[0,0],[4,0],[4,3]] or [[0,0],[4,0],[4,2],[0,2]] in metres.");
        }

        var points = new Point2D[path.Count];
        for (int i = 0; i < path.Count; i++)
        {
            IReadOnlyList<double>? p = path[i];
            if (p is null || p.Count != 2 || !PlanarMath.IsFinite(p[0]) || !PlanarMath.IsFinite(p[1]))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Each point of 'path' must be [x, y] with two numbers.", "Pass points in metres, for example [0, 0].");
            }

            points[i] = new Point2D(p[0], p[1]);
            if (i > 0 && PlanarMath.Distance(points[i - 1], points[i]) < 0.1)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Two consecutive points of 'path' are closer than 0.1 m.", "Pass distinct points.");
            }
        }

        return points;
    }

    private static BimproxyException TooShort(double needed, double available, string what) => new(
        ErrorCodes.InvalidArguments,
        string.Format(
            CultureInfo.InvariantCulture,
            "The stairs do not fit: they need {0:0.00} m along {1}, which gives {2:0.00} m.",
            needed,
            what,
            available),
        "Lengthen the path, use an L-shaped path, or choose a stairs type with a higher riser or a shorter tread.",
        ErrorDetails.Technical(
            ("neededMetres", needed.ToString("0.00", CultureInfo.InvariantCulture)),
            ("availableMetres", available.ToString("0.00", CultureInfo.InvariantCulture))));

    private static Point2D Unit(Point2D a, Point2D b)
    {
        double length = PlanarMath.Distance(a, b);
        return new Point2D((b.X - a.X) / length, (b.Y - a.Y) / length);
    }

    private static Point2D Along(Point2D origin, Point2D direction, double distance) =>
        new(origin.X + (direction.X * distance), origin.Y + (direction.Y * distance));
}
