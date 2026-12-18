// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Materials;

namespace BIMproxy.Core.Tests.Materials;

public sealed class MaterialAssetUnitsTests
{
    [Fact]
    public void Density_of_water_is_about_28_kilograms_per_cubic_foot()
    {
        MaterialAssetUnits.DensityToInternal(1000).Should().BeApproximately(28.3168, 1e-3);
    }

    [Fact]
    public void Conductivity_converts_per_foot()
    {
        MaterialAssetUnits.ConductivityToInternal(0.3048).Should().BeApproximately(1.0, 1e-12);
    }

    [Fact]
    public void Specific_heat_converts_per_square_foot()
    {
        MaterialAssetUnits.SpecificHeatToInternal(0.3048 * 0.3048).Should().BeApproximately(1.0, 1e-12);
    }

    [Fact]
    public void Stress_in_newtons_per_foot_metre_converts_to_megapascals()
    {
        // 1 MPa = 1e6 N/m2 = 1e6 * 0.3048 N/(ft.m).
        MaterialAssetUnits.StressToMegapascals(304_800).Should().BeApproximately(1.0, 1e-12);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(210_000)]
    public void Stress_round_trips_through_megapascals(double megapascals)
    {
        MaterialAssetUnits.StressToInternal(1).Should().BeApproximately(304_800, 1e-6);
        MaterialAssetUnits.StressToMegapascals(MaterialAssetUnits.StressToInternal(megapascals)).Should().BeApproximately(megapascals, 1e-9);
    }

    [Theory]
    [InlineData(0.9)]
    [InlineData(2.5)]
    [InlineData(840)]
    [InlineData(2400)]
    public void Conversions_round_trip(double value)
    {
        MaterialAssetUnits.ConductivityFromInternal(MaterialAssetUnits.ConductivityToInternal(value)).Should().BeApproximately(value, 1e-9);
        MaterialAssetUnits.SpecificHeatFromInternal(MaterialAssetUnits.SpecificHeatToInternal(value)).Should().BeApproximately(value, 1e-9);
        MaterialAssetUnits.DensityFromInternal(MaterialAssetUnits.DensityToInternal(value)).Should().BeApproximately(value, 1e-9);
    }
}
