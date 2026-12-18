// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Geometry;

/// <summary>A horizontal circular arc in project metres, with its direction of travel (no Revit dependency).</summary>
/// <param name="CenterX">Centre X in metres</param>
/// <param name="CenterY">Centre Y in metres</param>
/// <param name="Radius">Radius in metres</param>
/// <param name="StartAngleDegrees">Angle of the start point about the centre, in (-180, 180]</param>
/// <param name="SweepDegrees">Signed sweep from start to end: positive counter-clockwise, in (-360, 360), never 0</param>
public readonly record struct Arc2D(double CenterX, double CenterY, double Radius, double StartAngleDegrees, double SweepDegrees)
{
    /// <summary>Gets the angle of the end point: start plus sweep (may leave (-180, 180]).</summary>
    public double EndAngleDegrees => StartAngleDegrees + SweepDegrees;

    /// <summary>Gets a value indicating whether the arc runs counter-clockwise from start to end.</summary>
    public bool IsCounterclockwise => SweepDegrees > 0.0;

    /// <summary>Gets the arc length in metres.</summary>
    public double LengthMetres => Radius * Math.Abs(SweepDegrees) * Math.PI / 180.0;

    /// <summary>Gets the point halfway along the arc.</summary>
    public (double X, double Y) MidPoint
    {
        get
        {
            double a = (StartAngleDegrees + (SweepDegrees / 2.0)) * Math.PI / 180.0;
            return (CenterX + (Radius * Math.Cos(a)), CenterY + (Radius * Math.Sin(a)));
        }
    }

    /// <summary>Gets the unit tangent at the start, in the direction of travel.</summary>
    public (double X, double Y) StartTangent => TangentAt(StartAngleDegrees);

    /// <summary>Gets the unit tangent at the end, in the direction of travel.</summary>
    public (double X, double Y) EndTangent => TangentAt(EndAngleDegrees);

    private (double X, double Y) TangentAt(double angleDegrees)
    {
        double a = angleDegrees * Math.PI / 180.0;
        return IsCounterclockwise ? (-Math.Sin(a), Math.Cos(a)) : (Math.Sin(a), -Math.Cos(a));
    }
}

/// <summary>Why three points do not define a usable arc.</summary>
public enum ArcFailure
{
    /// <summary>No failure.</summary>
    None,

    /// <summary>The middle point coincides with an end, or the two ends coincide.</summary>
    CoincidentPoints,

    /// <summary>The three points lie on one line, or so nearly that the radius exceeds <see cref="ArcMath.MaxRadiusMetres"/>.</summary>
    Collinear,
}

/// <summary>Pure arc geometry of walls on arcs: the arc through three points, tangency (no Revit dependency).</summary>
public static class ArcMath
{
    /// <summary>Largest radius accepted, in metres (a flatter arc is a straight segment).</summary>
    public const double MaxRadiusMetres = 9000.0;

    /// <summary>Angle in degrees up to which two directions of travel are tangent.</summary>
    public const double TangentToleranceDegrees = 0.1;

    /// <summary>Distance in metres under which two points are the same point.</summary>
    public const double CoincidentToleranceMetres = 1e-6;

    /// <summary>
    /// Builds the arc that runs from <paramref name="start"/> to <paramref name="end"/> through <paramref name="through"/>,
    /// or reports why it cannot.
    /// </summary>
    public static bool TryThroughPoints(
        (double X, double Y) start,
        (double X, double Y) through,
        (double X, double Y) end,
        out Arc2D arc,
        out ArcFailure failure)
    {
        arc = default;
        if (Distance(start, through) < CoincidentToleranceMetres
            || Distance(through, end) < CoincidentToleranceMetres
            || Distance(start, end) < CoincidentToleranceMetres)
        {
            failure = ArcFailure.CoincidentPoints;
            return false;
        }

        // Relative to the start point: the circumcentre stays well conditioned far from the origin.
        double bx = through.X - start.X;
        double by = through.Y - start.Y;
        double cx = end.X - start.X;
        double cy = end.Y - start.Y;
        double d = 2.0 * ((bx * cy) - (by * cx));
        double chord = Math.Sqrt((cx * cx) + (cy * cy));
        if ((Math.Abs(d) / (2.0 * chord)) < CoincidentToleranceMetres)
        {
            failure = ArcFailure.Collinear;
            return false;
        }

        double b2 = (bx * bx) + (by * by);
        double c2 = (cx * cx) + (cy * cy);
        double ux = ((cy * b2) - (by * c2)) / d;
        double uy = ((bx * c2) - (cx * b2)) / d;
        double radius = Math.Sqrt((ux * ux) + (uy * uy));
        if (radius > MaxRadiusMetres)
        {
            failure = ArcFailure.Collinear;
            return false;
        }

        double centerX = start.X + ux;
        double centerY = start.Y + uy;
        double startAngle = Math.Atan2(start.Y - centerY, start.X - centerX);
        double endAngle = Math.Atan2(end.Y - centerY, end.X - centerX);

        // The orientation of start, through, end gives the direction of travel.
        bool counterclockwise = ((bx * (end.Y - through.Y)) - (by * (end.X - through.X))) > 0.0;
        double sweep = counterclockwise
            ? NormalizeToTwoPi(endAngle - startAngle)
            : -NormalizeToTwoPi(startAngle - endAngle);

        arc = new Arc2D(centerX, centerY, radius, NormalizeDegrees(startAngle * 180.0 / Math.PI), sweep * 180.0 / Math.PI);
        failure = ArcFailure.None;
        return true;
    }

    /// <summary>Gets the angle in degrees, in [0, 180], between two directions (0 when either has no length).</summary>
    public static double DeflectionDegrees((double X, double Y) a, (double X, double Y) b)
    {
        double la = Math.Sqrt((a.X * a.X) + (a.Y * a.Y));
        double lb = Math.Sqrt((b.X * b.X) + (b.Y * b.Y));
        if (la < 1e-12 || lb < 1e-12)
        {
            return 0.0;
        }

        double cross = (a.X * b.Y) - (a.Y * b.X);
        double dot = (a.X * b.X) + (a.Y * b.Y);
        return Math.Abs(Math.Atan2(cross, dot)) * 180.0 / Math.PI;
    }

    /// <summary>Gets a value indicating whether two directions of travel differ by at most <see cref="TangentToleranceDegrees"/>.</summary>
    public static bool AreTangent((double X, double Y) a, (double X, double Y) b) =>
        DeflectionDegrees(a, b) <= TangentToleranceDegrees;

    /// <summary>Normalizes an angle in degrees to (-180, 180].</summary>
    public static double NormalizeDegrees(double degrees)
    {
        double r = degrees % 360.0;
        if (r > 180.0)
        {
            r -= 360.0;
        }
        else if (r <= -180.0)
        {
            r += 360.0;
        }

        return r;
    }

    private static double NormalizeToTwoPi(double radians)
    {
        double twoPi = 2.0 * Math.PI;
        double r = radians % twoPi;
        return r <= 0.0 ? r + twoPi : r;
    }

    private static double Distance((double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
