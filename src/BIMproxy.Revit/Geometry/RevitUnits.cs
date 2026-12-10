// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;
using BIMproxy.Core.Units;

namespace BIMproxy.Revit.Geometry;

/// <summary>
/// The one place that converts Revit internal units (feet, square feet, cubic feet) to the metric values BIMproxy sends and
/// receives.
/// </summary>
internal static class RevitUnits
{
    /// <summary>Converts metres to internal feet.</summary>
    public static double ToFeet(double metres) => UnitUtils.ConvertToInternalUnits(metres, UnitTypeId.Meters);

    /// <summary>Converts internal feet to metres, not rounded.</summary>
    public static double ToMetres(double feet) => UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters);

    /// <summary>Converts internal feet to metres rounded for a response (-0 is 0).</summary>
    public static double ToRoundedMetres(double feet) => Quantities.RoundLength(ToMetres(feet));

    /// <summary>Converts internal square feet to rounded square metres.</summary>
    public static double ToRoundedSquareMetres(double squareFeet) =>
        Quantities.RoundArea(UnitUtils.ConvertFromInternalUnits(squareFeet, UnitTypeId.SquareMeters));

    /// <summary>Converts internal cubic feet to rounded cubic metres.</summary>
    public static double ToRoundedCubicMetres(double cubicFeet) =>
        Quantities.RoundVolume(UnitUtils.ConvertFromInternalUnits(cubicFeet, UnitTypeId.CubicMeters));
}
