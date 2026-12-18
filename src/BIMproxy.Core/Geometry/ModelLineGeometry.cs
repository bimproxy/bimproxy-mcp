// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Geometry;

/// <summary>A polyline of model lines: its points in the plane they share, and that plane.</summary>
/// <param name="Points">The points in metres, moved onto the plane</param>
/// <param name="Origin">A point of the plane, in metres</param>
/// <param name="Normal">Unit normal of the plane</param>
public sealed record ModelLinePlan(IReadOnlyList<Point3D> Points, Point3D Origin, Point3D Normal);

/// <summary>Pure rules of the <c>model_line</c> kind of <c>draw_detail</c>: points, and the one plane they lie in.</summary>
public static class ModelLineGeometry
{
    /// <summary>Largest distance of a point to the plane of the others, in metres.</summary>
    public const double PlaneToleranceMetres = 0.001;

    private const double Parallel = 1e-6;

    /// <summary>Validates the points of a polyline of model lines and finds the plane they share.</summary>
    /// <param name="points">Points <c>[x, y]</c> or <c>[x, y, z]</c> in metres (z defaults to 0)</param>
    /// <param name="closed">Whether the last point joins the first one</param>
    /// <param name="minSegmentMetres">Shortest segment accepted</param>
    /// <param name="parameterName">JSON parameter name for error messages</param>
    public static ModelLinePlan Plan(IReadOnlyList<IReadOnlyList<double>>? points, bool closed, double minSegmentMetres, string parameterName = "points")
    {
        if (points is null || points.Count < (closed ? 3 : 2))
        {
            throw Invalid(parameterName, closed ? "needs at least 3 points to close" : "needs at least 2 points", "Pass the vertices in order, for example [[0,0,0],[5,0,0],[5,3,0]].");
        }

        if (points.Count > AnnotationRules.MaxPolylinePoints)
        {
            throw Invalid(parameterName, "has more than 200 points", "Split the line in several calls.");
        }

        var list = new List<Point3D>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            IReadOnlyList<double>? point = points[i];
            if (point is null || point.Count is < 2 or > 3 || !IsFinite(point[0]) || !IsFinite(point[1]) || (point.Count == 3 && !IsFinite(point[2])))
            {
                throw Invalid(parameterName, "has a point that is not [x, y] or [x, y, z] with finite numbers", "Each point is [x, y, z] in project metres; z defaults to 0.", i);
            }

            var next = new Point3D(point[0], point[1], point.Count == 3 ? point[2] : 0);
            if (list.Count > 0 && Distance(list[list.Count - 1], next) < minSegmentMetres)
            {
                throw Invalid(parameterName, "has two consecutive points too close to each other", "Remove duplicate points; every segment must be longer than a few millimetres.", i);
            }

            list.Add(next);
        }

        if (closed && Distance(list[list.Count - 1], list[0]) < minSegmentMetres)
        {
            throw Invalid(parameterName, "ends on its first point", "A closed line joins the last point to the first one by itself: remove the repeated point.", list.Count - 1);
        }

        (Point3D origin, Point3D normal) = PlaneOf(list, minSegmentMetres);
        var projected = new List<Point3D>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            double distance = Dot(Sub(list[i], origin), normal);
            if (Math.Abs(distance) > PlaneToleranceMetres)
            {
                throw Invalid(parameterName, "has points that are not in one plane", "Model lines of one call share a plane: draw each plane in its own call.", i);
            }

            projected.Add(new Point3D(list[i].X - (normal.X * distance), list[i].Y - (normal.Y * distance), list[i].Z - (normal.Z * distance)));
        }

        return new ModelLinePlan(projected, origin, normal);
    }

    /// <summary>Distance in metres from <paramref name="point"/> to the line through <paramref name="a"/> and <paramref name="b"/>.</summary>
    public static double DistanceToLine(Point3D point, Point3D a, Point3D b)
    {
        Point3D direction = Sub(b, a);
        double length = Length(direction);
        return length < 1e-12 ? Distance(point, a) : Length(Cross(direction, Sub(point, a))) / length;
    }

    private static (Point3D Origin, Point3D Normal) PlaneOf(List<Point3D> points, double minMetres)
    {
        Point3D origin = points[0];
        Point3D direction = Sub(points[1], origin);
        for (int i = 2; i < points.Count; i++)
        {
            if (DistanceToLine(points[i], origin, points[1]) > minMetres)
            {
                return (origin, Unit(Cross(direction, Sub(points[i], origin))));
            }
        }

        // Every point is on one line: any plane through it will do. A horizontal one when the line is, else the vertical one.
        Point3D axis = Unit(direction);
        if (Math.Abs(axis.Z) < Parallel)
        {
            return (origin, new Point3D(0, 0, 1));
        }

        Point3D horizontal = Math.Abs(axis.X) < Parallel && Math.Abs(axis.Y) < Parallel ? new Point3D(1, 0, 0) : Unit(Cross(new Point3D(0, 0, 1), axis));
        return (origin, horizontal);
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static Point3D Sub(Point3D a, Point3D b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    private static double Dot(Point3D a, Point3D b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static Point3D Cross(Point3D a, Point3D b) => new((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));

    private static double Length(Point3D a) => Math.Sqrt(Dot(a, a));

    private static double Distance(Point3D a, Point3D b) => Length(Sub(a, b));

    private static Point3D Unit(Point3D a)
    {
        double length = Length(a);
        return new Point3D(a.X / length, a.Y / length, a.Z / length);
    }

    private static BimproxyException Invalid(string parameterName, string problem, string hint, int? index = null) =>
        new(
            ErrorCodes.InvalidArguments,
            "'" + parameterName + "' " + problem + ".",
            hint,
            index is { } i ? ErrorDetails.Technical(("pointIndex", i.ToString(CultureInfo.InvariantCulture))) : null);
}
