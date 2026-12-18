// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class BeamSystemLayoutTests
{
    private static readonly (double X, double Y)[] Rectangle = [(0, 0), (10, 0), (10, 6), (0, 6)];

    [Fact]
    public void Beams_run_along_the_direction_edge_and_are_spread_over_the_perpendicular_width()
    {
        BeamSystemLayout.ExpectedBeams(Rectangle, 0, 1.5).Should().Be(5);
        BeamSystemLayout.ExpectedBeams(Rectangle, 1, 1.5).Should().Be(7);
    }

    [Fact]
    public void A_tiny_spacing_gives_a_count_far_above_the_limit()
    {
        BeamSystemLayout.ExpectedBeams(Rectangle, 0, 0.001).Should().BeGreaterThan(BeamSystemLayout.MaxBeams);
    }

    [Fact]
    public void A_spacing_wider_than_the_outline_still_gives_one_beam()
    {
        BeamSystemLayout.ExpectedBeams(Rectangle, 0, 50).Should().Be(1);
    }

    [Fact]
    public void An_astronomic_ratio_is_capped_instead_of_overflowing()
    {
        BeamSystemLayout.ExpectedBeams(Rectangle, 0, 1e-300).Should().Be(int.MaxValue);
    }
}
