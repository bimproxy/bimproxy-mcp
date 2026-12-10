// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Geometry.References;

/// <summary>A straight segment in plan, in any one length unit (metres or feet: the functions never convert).</summary>
/// <param name="X1">Start X.</param>
/// <param name="Y1">Start Y.</param>
/// <param name="X2">End X.</param>
/// <param name="Y2">End Y.</param>
public readonly record struct PlanLine(double X1, double Y1, double X2, double Y2)
{
    /// <summary>Gets the length of the segment.</summary>
    public double Length => Math.Sqrt(((X2 - X1) * (X2 - X1)) + ((Y2 - Y1) * (Y2 - Y1)));
}

/// <summary>A 2D point.</summary>
/// <param name="X">X.</param>
/// <param name="Y">Y.</param>
public readonly record struct PlanXY(double X, double Y);

/// <summary>Result of the intersection of two lines.</summary>
/// <param name="Point">The intersection.</param>
/// <param name="T">Parameter on the first line (0 at its start, 1 at its end).</param>
/// <param name="U">Parameter on the second line.</param>
public readonly record struct LineIntersection(PlanXY Point, double T, double U);
