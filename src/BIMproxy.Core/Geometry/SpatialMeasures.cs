// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Geometry;

/// <summary>Pure arithmetic of the room, area and space tools: arc tessellation and wall finish areas.</summary>
public static class SpatialMeasures
{
    /// <summary>Smallest tessellation tolerance accepted, in metres.</summary>
    public const double MinToleranceMetres = 0.001;

    /// <summary>Largest tessellation tolerance accepted, in metres.</summary>
    public const double MaxToleranceMetres = 1.0;

    /// <summary>Default tessellation tolerance, in metres.</summary>
    public const double DefaultToleranceMetres = 0.02;

    /// <summary>Returns the number of chords that approximate an arc within a maximum distance to the true curve.</summary>
    /// <param name="radius">Arc radius (any length unit, the same as <paramref name="tolerance"/>).</param>
    /// <param name="sweepRadians">Absolute sweep angle of the arc, in radians.</param>
    /// <param name="tolerance">Largest allowed distance between a chord and the arc.</param>
    /// <returns>At least 1 chord, at most 512.</returns>
    public static int ArcSegments(double radius, double sweepRadians, double tolerance)
    {
        if (radius <= 0 || sweepRadians <= 0 || tolerance <= 0)
        {
            return 1;
        }

        if (tolerance >= radius)
        {
            return Math.Max(1, (int)Math.Ceiling(sweepRadians / Math.PI));
        }

        double step = 2 * Math.Acos(1 - (tolerance / radius));
        int count = (int)Math.Ceiling(sweepRadians / step);
        return Math.Min(512, Math.Max(1, count));
    }

    /// <summary>Returns the net area of a wall finish: length times height minus the openings, never negative.</summary>
    /// <param name="lengthMetres">Length of the wall along the room, in metres.</param>
    /// <param name="heightMetres">Height of the finish, in metres.</param>
    /// <param name="openingsSquareMetres">Area of the doors and windows in that wall, in square metres.</param>
    /// <returns>Net area in square metres.</returns>
    public static double NetWallArea(double lengthMetres, double heightMetres, double openingsSquareMetres) =>
        Math.Max(0, (lengthMetres * heightMetres) - openingsSquareMetres);

    /// <summary>Validates and returns a tessellation tolerance, or the default when none is given.</summary>
    /// <param name="requested">Requested tolerance in metres, or null.</param>
    /// <returns>The tolerance to use, or null when the value is out of range.</returns>
    public static double? ResolveTolerance(double? requested)
    {
        if (requested is null)
        {
            return DefaultToleranceMetres;
        }

        return requested is >= MinToleranceMetres and <= MaxToleranceMetres ? requested : null;
    }
}
