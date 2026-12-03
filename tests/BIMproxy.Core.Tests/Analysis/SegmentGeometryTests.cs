// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Analysis;

namespace BIMproxy.Core.Tests.Analysis;

public sealed class SegmentGeometryTests
{
    [Fact]
    public void Skew_segments_meet_at_their_interiors()
    {
        // Two perpendicular segments crossing in projection, one metre apart in Z.
        var result = SegmentGeometry.ClosestPoints((-1, 0, 0), (1, 0, 0), (0, -1, 1), (0, 1, 1));

        result.Distance.Should().BeApproximately(1, 1e-9);
        result.OnFirst.Should().Be((0.0, 0.0, 0.0));
        result.OnSecond.Should().Be((0.0, 0.0, 1.0));
    }

    [Fact]
    public void Parallel_segments_give_the_gap()
    {
        SegmentGeometry.ClosestPoints((0, 0, 0), (2, 0, 0), (1, 3, 0), (4, 3, 0)).Distance.Should().BeApproximately(3, 1e-9);
    }

    [Fact]
    public void Segments_beyond_each_others_end_use_the_end_points()
    {
        SegmentGeometry.ClosestPoints((0, 0, 0), (1, 0, 0), (4, 4, 0), (4, 8, 0)).Distance.Should().BeApproximately(5, 1e-9);
    }

    [Fact]
    public void Degenerate_segments_are_points()
    {
        SegmentGeometry.ClosestPoints((0, 0, 0), (0, 0, 0), (3, 4, 0), (3, 4, 0)).Distance.Should().BeApproximately(5, 1e-9);
        SegmentGeometry.ClosestPoints((0, 0, 0), (0, 0, 0), (0, 2, 0), (0, 6, 0)).Distance.Should().BeApproximately(2, 1e-9);
    }
}
