// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Units;

/// <summary>Physical quantity kind used to select rounding precision for parameter values.</summary>
public enum ParameterQuantityKind
{
    /// <summary>Length in metres.</summary>
    Length = 0,

    /// <summary>Area in square metres.</summary>
    Area = 1,

    /// <summary>Volume in cubic metres.</summary>
    Volume = 2,

    /// <summary>Angle (degrees for parameter values, radians for internal geometry).</summary>
    Angle = 3,

    /// <summary>Any other numeric parameter value.</summary>
    Other = 4,
}

/// <summary>Consistent rounding of values returned to the AI (compact, no false precision).</summary>
public static class Quantities
{
    /// <summary>Number of decimals of lengths in metres (0.1 mm).</summary>
    public const int LengthDecimals = 4;

    /// <summary>Number of decimals of areas in square metres.</summary>
    public const int AreaDecimals = 4;

    /// <summary>Number of decimals of volumes in cubic metres.</summary>
    public const int VolumeDecimals = 4;

    /// <summary>Number of decimals of angles in radians.</summary>
    public const int AngleDecimals = 6;

    /// <summary>Number of decimals of other floating-point parameter values.</summary>
    public const int NumberDecimals = 6;

    /// <summary>Rounds a length in metres.</summary>
    /// <param name="metres">Length in metres.</param>
    /// <returns>The rounded length; -0 is normalized to 0.</returns>
    public static double RoundLength(double metres) => RoundDecimals(metres, LengthDecimals);

    /// <summary>Rounds an area in square metres.</summary>
    /// <param name="squareMetres">Area in square metres.</param>
    /// <returns>The rounded area; -0 is normalized to 0.</returns>
    public static double RoundArea(double squareMetres) => RoundDecimals(squareMetres, AreaDecimals);

    /// <summary>Rounds a volume in cubic metres.</summary>
    /// <param name="cubicMetres">Volume in cubic metres.</param>
    /// <returns>The rounded volume; -0 is normalized to 0.</returns>
    public static double RoundVolume(double cubicMetres) => RoundDecimals(cubicMetres, VolumeDecimals);

    /// <summary>Rounds an angle in radians.</summary>
    /// <param name="radians">Angle in radians.</param>
    /// <returns>The rounded angle; -0 is normalized to 0.</returns>
    public static double RoundAngle(double radians) => RoundDecimals(radians, AngleDecimals);

    /// <summary>Rounds a general numeric parameter value.</summary>
    /// <param name="value">Numeric value.</param>
    /// <returns>The rounded value; -0 is normalized to 0.</returns>
    public static double RoundNumber(double value) => RoundDecimals(value, NumberDecimals);

    /// <summary>Rounds a value according to its <see cref="ParameterQuantityKind"/>, rejecting non-finite numbers.</summary>
    /// <param name="value">Raw converted value.</param>
    /// <param name="kind">Physical quantity kind.</param>
    /// <param name="rounded">Rounded finite value when this method returns true.</param>
    /// <returns>True when <paramref name="value"/> is finite; false for NaN or Infinity.</returns>
    public static bool TryRoundFinite(double value, ParameterQuantityKind kind, out double rounded)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            rounded = 0;
            return false;
        }

        rounded = kind switch
        {
            ParameterQuantityKind.Length => RoundLength(value),
            ParameterQuantityKind.Area => RoundArea(value),
            ParameterQuantityKind.Volume => RoundVolume(value),
            ParameterQuantityKind.Angle => RoundAngle(value),
            _ => RoundNumber(value),
        };
        return true;
    }

    private static double RoundDecimals(double value, int decimals)
    {
        double rounded = Math.Round(value, decimals, MidpointRounding.AwayFromZero);
        return rounded == 0 ? 0 : rounded;
    }
}
