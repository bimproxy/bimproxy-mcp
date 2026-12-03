// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class SpatialMeasuresTests
{
    [Fact]
    public void A_quarter_circle_of_two_metres_needs_a_few_chords_within_two_centimetres()
    {
        int count = SpatialMeasures.ArcSegments(2.0, System.Math.PI / 2, 0.02);

        // Each chord spans about 2 * acos(1 - 0.01) = 0.283 rad: 6 chords cover a quarter circle.
        count.Should().Be(6);
    }

    [Fact]
    public void A_smaller_tolerance_never_gives_fewer_chords()
    {
        int coarse = SpatialMeasures.ArcSegments(5.0, System.Math.PI, 0.1);
        int fine = SpatialMeasures.ArcSegments(5.0, System.Math.PI, 0.001);

        fine.Should().BeGreaterThan(coarse);
    }

    [Theory]
    [InlineData(0, 1, 0.01)]
    [InlineData(1, 0, 0.01)]
    [InlineData(1, 1, 0)]
    public void Degenerate_arcs_give_one_chord(double radius, double sweep, double tolerance)
    {
        SpatialMeasures.ArcSegments(radius, sweep, tolerance).Should().Be(1);
    }

    [Fact]
    public void The_chord_count_is_capped()
    {
        SpatialMeasures.ArcSegments(1000, 6.0, 0.0001).Should().Be(512);
    }

    [Fact]
    public void Net_wall_area_subtracts_openings_and_is_never_negative()
    {
        SpatialMeasures.NetWallArea(10, 2.5, 4.2).Should().BeApproximately(20.8, 1e-9);
        SpatialMeasures.NetWallArea(1, 1, 5).Should().Be(0);
    }

    [Theory]
    [InlineData(null, 0.02)]
    [InlineData(0.5, 0.5)]
    public void Tolerance_defaults_and_accepts_the_range(double? requested, double expected)
    {
        SpatialMeasures.ResolveTolerance(requested).Should().Be(expected);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(2.0)]
    public void Tolerance_outside_the_range_is_refused(double requested)
    {
        SpatialMeasures.ResolveTolerance(requested).Should().BeNull();
    }
}
