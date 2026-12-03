// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class CurveSimplifierTests
{
    [Fact]
    public void Downsample_preserves_all_points_when_already_within_limit()
    {
        var input = new Point3D[]
        {
            new(0.0, 0.0, 0.0),
            new(1.23456, 2.0, 0.0),
            new(3.0, 0.0, -0.00001),
        };

        IReadOnlyList<Point3D> output = CurveSimplifier.DownsamplePolyline(input, maxPoints: 32);

        output.Should().Equal(
            new Point3D(0.0, 0.0, 0.0),
            new Point3D(1.2346, 2.0, 0.0),
            new Point3D(3.0, 0.0, 0.0));
    }

    [Fact]
    public void Downsample_caps_dense_polyline_to_32_points_preserving_endpoints()
    {
        Point3D[] input = Enumerable.Range(0, 100)
            .Select(i => new Point3D(i * 0.1, Math.Sin(i * 0.1), 0.0))
            .ToArray();

        IReadOnlyList<Point3D> output = CurveSimplifier.DownsamplePolyline(input, maxPoints: 32);

        output.Should().HaveCount(32);
        output[0].Should().Be(CoordinateFrameTransform.RoundPoint(input[0]));
        output[31].Should().Be(CoordinateFrameTransform.RoundPoint(input[99]));
        output.Select(p => p.X).Should().BeInAscendingOrder();
    }

    [Fact]
    public void Downsample_handles_empty_input_and_rejects_invalid_limit()
    {
        CurveSimplifier.DownsamplePolyline([], maxPoints: 32).Should().BeEmpty();

        Action badLimit = () => _ = CurveSimplifier.DownsamplePolyline([new Point3D(0, 0, 0)], maxPoints: 1);
        badLimit.Should().Throw<ArgumentOutOfRangeException>();
    }
}
