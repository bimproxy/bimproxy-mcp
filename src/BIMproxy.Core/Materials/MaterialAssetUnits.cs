// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Core.Materials;

/// <summary>
/// Conversions between the SI values used by <c>manage_materials</c> and the internal Revit units of thermal and
/// structural assets (feet, kilograms, kelvins, seconds), documented on <c>ThermalAsset</c> and <c>StructuralAsset</c>.
/// </summary>
public static class MaterialAssetUnits
{
    private const double MetresPerFoot = 0.3048;

    /// <summary>Converts a thermal conductivity from W/(m.K) to Revit's (ft.kg)/(K.s3).</summary>
    /// <param name="wattsPerMetreKelvin">Value in W/(m.K).</param>
    /// <returns>Value in internal units.</returns>
    public static double ConductivityToInternal(double wattsPerMetreKelvin) => wattsPerMetreKelvin / MetresPerFoot;

    /// <summary>Converts a thermal conductivity from Revit's (ft.kg)/(K.s3) to W/(m.K).</summary>
    /// <param name="internalValue">Value in internal units.</param>
    /// <returns>Value in W/(m.K).</returns>
    public static double ConductivityFromInternal(double internalValue) => internalValue * MetresPerFoot;

    /// <summary>Converts a specific heat from J/(kg.K) to Revit's ft2/(K.s2).</summary>
    /// <param name="joulesPerKilogramKelvin">Value in J/(kg.K).</param>
    /// <returns>Value in internal units.</returns>
    public static double SpecificHeatToInternal(double joulesPerKilogramKelvin) => joulesPerKilogramKelvin / (MetresPerFoot * MetresPerFoot);

    /// <summary>Converts a specific heat from Revit's ft2/(K.s2) to J/(kg.K).</summary>
    /// <param name="internalValue">Value in internal units.</param>
    /// <returns>Value in J/(kg.K).</returns>
    public static double SpecificHeatFromInternal(double internalValue) => internalValue * MetresPerFoot * MetresPerFoot;

    /// <summary>Converts a density from kg/m3 to Revit's kg/ft3.</summary>
    /// <param name="kilogramsPerCubicMetre">Value in kg/m3.</param>
    /// <returns>Value in internal units.</returns>
    public static double DensityToInternal(double kilogramsPerCubicMetre) => kilogramsPerCubicMetre * MetresPerFoot * MetresPerFoot * MetresPerFoot;

    /// <summary>Converts a density from Revit's kg/ft3 to kg/m3.</summary>
    /// <param name="internalValue">Value in internal units.</param>
    /// <returns>Value in kg/m3.</returns>
    public static double DensityFromInternal(double internalValue) => internalValue / (MetresPerFoot * MetresPerFoot * MetresPerFoot);

    /// <summary>Converts a stress or modulus from Revit's N/(ft.m) to megapascals.</summary>
    /// <param name="internalValue">Value in internal units (newtons per foot-metre).</param>
    /// <returns>Value in MPa.</returns>
    public static double StressToMegapascals(double internalValue) => internalValue / MetresPerFoot / 1_000_000.0;
}
