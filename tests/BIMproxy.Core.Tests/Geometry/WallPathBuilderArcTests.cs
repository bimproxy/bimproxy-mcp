// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class WallPathBuilderArcTests
{
    private static readonly double Q = Math.Cos(-Math.PI / 4);

    // The rounded low wall of the school model: a line, a quarter circle, a line.
    private static readonly IReadOnlyList<IReadOnlyList<double>> LowWall =
    [
        [24.0, 16.0],
        [30.0, 16.0],
        [34.0, 20.0],
        [34.0, 24.0],
    ];

    private static WallArcInput Arc(int segment, double x, double y) => new() { Segment = segment, Through = new PlanPoint(x, y) };

    private static BimproxyException Refusal(Action action)
    {
        BimproxyException error = action.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Hint.Should().NotBeNullOrWhiteSpace("every refusal says what to do");
        return error;
    }

    [Fact]
    public void A_named_segment_becomes_an_arc_and_the_others_stay_straight()
    {
        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(2, 30 + (4 * Q), 20 - (4 * Q))]);

        segments.Should().HaveCount(3);
        segments[0].Arc.Should().BeNull();
        segments[2].Arc.Should().BeNull();
        Arc2D arc = segments[1].Arc!.Value;
        arc.CenterX.Should().BeApproximately(30, 1e-9);
        arc.CenterY.Should().BeApproximately(20, 1e-9);
        arc.Radius.Should().BeApproximately(4, 1e-9);
        segments[1].LengthMetres.Should().BeApproximately(2 * Math.PI, 1e-9, "an arc segment measures its arc, not its chord");
        segments[0].LengthMetres.Should().BeApproximately(6, 1e-9);
    }

    [Fact]
    public void The_segment_numbers_start_at_one_and_the_closing_segment_is_the_last()
    {
        IReadOnlyList<IReadOnlyList<double>> square = [[0.0, 0.0], [10.0, 0.0], [10.0, 10.0], [0.0, 10.0]];

        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(square, closed: true, [Arc(1, 5, -2), Arc(4, -2, 5)]);

        segments.Should().HaveCount(4);
        segments.Select(static s => s.Arc is not null).Should().Equal(true, false, false, true);
        segments[3].StartX.Should().Be(0);
        segments[3].StartY.Should().Be(10);
        segments[3].EndY.Should().Be(0);
    }

    [Fact]
    public void A_closed_loop_of_two_arcs_is_two_half_circles()
    {
        IReadOnlyList<IReadOnlyList<double>> ends = [[0.0, 0.0], [10.0, 0.0]];

        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(ends, closed: true, [Arc(1, 5, 5), Arc(2, 5, -5)]);

        segments.Should().HaveCount(2);
        segments.Select(static s => s.Arc!.Value.Radius).Should().AllSatisfy(r => r.Should().BeApproximately(5, 1e-9));
        segments.Sum(static s => Math.Abs(s.Arc!.Value.SweepDegrees)).Should().BeApproximately(360, 1e-9);
    }

    [Fact]
    public void Without_arcs_the_result_is_the_same_as_before()
    {
        WallPathBuilder.BuildSegments(LowWall, closed: false, arcs: null)
            .Should().Equal(WallPathBuilder.BuildSegments(LowWall, closed: false));
        WallPathBuilder.BuildSegments(LowWall, closed: false, arcs: []).Should().HaveCount(3);
    }

    [Fact]
    public void A_segment_that_does_not_exist_is_refused_with_the_count_of_segments()
    {
        BimproxyException zero = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(0, 31, 17)]));
        BimproxyException four = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(4, 31, 17)]));
        BimproxyException negative = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(-1, 31, 17)]));

        zero.Message.Should().Contain("segment 0").And.Contain("3 segment");
        four.Message.Should().Contain("segment 4");
        four.Hint.Should().Contain("numbered from 1");
        negative.Message.Should().Contain("-1");
    }

    [Fact]
    public void The_closing_segment_exists_only_for_a_closed_loop()
    {
        IReadOnlyList<IReadOnlyList<double>> triangle = [[0.0, 0.0], [10.0, 0.0], [5.0, 8.0]];

        WallPathBuilder.BuildSegments(triangle, closed: true, [Arc(3, 1, 6)]).Should().HaveCount(3);
        _ = Refusal(() => WallPathBuilder.BuildSegments(triangle, closed: false, [Arc(3, 1, 6)]));
    }

    [Fact]
    public void A_segment_named_twice_is_refused_even_with_the_same_point()
    {
        BimproxyException error = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(2, 31, 17), Arc(2, 31, 17)]));

        error.Message.Should().Contain("segment 2 twice");
    }

    [Fact]
    public void A_through_point_on_the_chord_asks_for_a_straight_segment()
    {
        BimproxyException error = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(2, 32, 18)]));

        error.Message.Should().Contain("on the line between its ends");
        error.Hint.Should().Contain("straight segment");
    }

    [Fact]
    public void A_through_point_on_an_end_is_refused()
    {
        BimproxyException error = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(2, 30, 16)]));

        error.Message.Should().Contain("on one of its ends");
    }

    [Fact]
    public void A_full_circle_in_one_segment_asks_for_two_arcs()
    {
        IReadOnlyList<IReadOnlyList<double>> loop = [[0.0, 0.0], [0.0, 0.0]];

        BimproxyException error = Refusal(() => WallPathBuilder.BuildSegments(loop, closed: false, [Arc(1, 5, 5)]));

        error.Message.Should().Contain("full circle");
        error.Hint.Should().Contain("two arcs");
    }

    [Fact]
    public void A_radius_under_half_the_wall_thickness_is_refused()
    {
        // Chord 0.2 m, 0.02 m off the chord: radius 0.26 m.
        IReadOnlyList<IReadOnlyList<double>> chord = [[0.0, 0.0], [0.2, 0.0]];

        WallPathBuilder.BuildSegments(chord, closed: false, [Arc(1, 0.1, 0.02)], minArcRadiusMetres: 0.15)[0].Arc!.Value.Radius
            .Should().BeApproximately(0.26, 1e-9, "a 0.3 m wall fits on it");
        BimproxyException error = Refusal(() => WallPathBuilder.BuildSegments(chord, closed: false, [Arc(1, 0.1, 0.02)], minArcRadiusMetres: 0.3));

        error.Message.Should().Contain("half the wall thickness").And.Contain("segment 1");
    }

    [Fact]
    public void An_arc_is_refused_when_its_through_point_is_not_finite_or_out_of_range()
    {
        _ = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(2, double.NaN, 17)]));
        _ = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, [Arc(2, 31, 9500)]));
    }

    [Fact]
    public void More_than_100_arcs_are_refused()
    {
        List<WallArcInput> arcs = [.. Enumerable.Range(1, CreateWallTool.MaxArcs + 1).Select(i => Arc(i, 0, 0))];

        _ = Refusal(() => WallPathBuilder.BuildSegments(LowWall, closed: false, arcs));
    }

    [Fact]
    public void A_short_chord_that_is_not_an_arc_keeps_its_existing_refusal()
    {
        BimproxyException error = Refusal(() => WallPathBuilder.BuildSegments([[0.0, 0.0], [0.0005, 0.0]], closed: false, arcs: null));

        error.Message.Should().Contain("too short");
    }
}
