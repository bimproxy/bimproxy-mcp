// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Hosted sweeps: the arguments of each kind, the choice of an edge, the runs of edges that follow each other.</summary>
public sealed class HostedSweepRulesTests
{
    private const double Tolerance = 0.3;
    private const double Tie = 0.001;

    [Theory]
    [InlineData("gutter", HostedSweepHost.Roof)]
    [InlineData("fascia", HostedSweepHost.Roof)]
    [InlineData("slab_edge", HostedSweepHost.Floor)]
    [InlineData("wall_sweep", HostedSweepHost.Wall)]
    [InlineData("reveal", HostedSweepHost.Wall)]
    public void Each_kind_has_its_host(string kind, HostedSweepHost host) => HostedSweepRules.HostOf(kind).Should().Be(host);

    [Theory]
    [InlineData(null)]
    [InlineData("Gutter")]
    [InlineData("sweep")]
    public void An_unknown_kind_is_refused_with_a_hint(string? kind)
    {
        BimproxyException error = Refusal(() => HostedSweepRules.HostOf(kind));

        error.Message.Should().Contain("'kind'");
        error.Hint.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void A_roof_or_a_floor_needs_one_to_fifty_edges_each_with_a_point_of_three_numbers()
    {
        HostedSweepRules.Check(Roof(Edges([24, 0, 4.5])), out IReadOnlyList<double[]> points).Should().BeNull();
        points.Should().ContainSingle().Which.Should().Equal(24, 0, 4.5);

        Refusal(() => HostedSweepRules.Check(Roof(null), out _)).Message.Should().Contain("1 to 50");
        Refusal(() => HostedSweepRules.Check(Roof([]), out _)).Message.Should().Contain("1 to 50");
        Refusal(() => HostedSweepRules.Check(Roof([.. Enumerable.Repeat(Edge(1, 2, 3), 51)]), out _)).Message.Should().Contain("1 to 50");
        Refusal(() => HostedSweepRules.Check(Roof(Edges([1, 2])), out _)).Message.Should().Contain("edges[0].near");
        Refusal(() => HostedSweepRules.Check(Roof([Edge(1, 2, 3), Edge(1, double.NaN, 3)]), out _)).Message.Should().Contain("edges[1].near");
    }

    [Fact]
    public void A_roof_refuses_the_wall_arguments_and_a_wall_refuses_edges()
    {
        Refusal(() => HostedSweepRules.Check(Roof(Edges([1, 2, 3])) with { Elevation = 1 }, out _)).Message.Should().Contain("for a wall");
        Refusal(() => HostedSweepRules.Check(Wall("wall_sweep") with { Edges = Edges([1, 2, 3]), Elevation = 1 }, out _)).Message.Should().Contain("'edges'");
    }

    [Fact]
    public void A_horizontal_sweep_takes_an_elevation_and_a_vertical_one_a_distance()
    {
        WallSweepPlan horizontal = HostedSweepRules.Check(Wall("wall_sweep") with { Elevation = 1 }, out _)!;
        horizontal.Should().Be(new WallSweepPlan(false, 1));

        WallSweepPlan vertical = HostedSweepRules.Check(Wall("reveal") with { Vertical = true, Distance = 2.5 }, out _)!;
        vertical.Should().Be(new WallSweepPlan(true, 2.5));

        Refusal(() => HostedSweepRules.Check(Wall("wall_sweep"), out _)).Message.Should().Contain("'elevation'");
        Refusal(() => HostedSweepRules.Check(Wall("wall_sweep") with { Elevation = 1, Distance = 2 }, out _)).Message.Should().Contain("no 'distance'");
        Refusal(() => HostedSweepRules.Check(Wall("reveal") with { Vertical = true }, out _)).Message.Should().Contain("'distance'");
        Refusal(() => HostedSweepRules.Check(Wall("reveal") with { Vertical = true, Distance = 1, Elevation = 1 }, out _)).Message.Should().Contain("no 'elevation'");
        Refusal(() => HostedSweepRules.Check(Wall("wall_sweep") with { Elevation = -1 }, out _)).Message.Should().Contain("'elevation'");
        Refusal(() => HostedSweepRules.Check(Wall("wall_sweep") with { Elevation = double.NaN }, out _)).Message.Should().Contain("'elevation'");
    }

    [Fact]
    public void A_wall_keeps_the_horizontal_offset_and_flip_and_refuses_the_vertical_offset_and_angle()
    {
        HostedSweepRules.Check(Wall("wall_sweep") with { Elevation = 1, HorizontalOffset = 0.02, Flip = true }, out _).Should().NotBeNull();

        Refusal(() => HostedSweepRules.Check(Wall("wall_sweep") with { Elevation = 1, VerticalOffset = 0.1 }, out _)).Message.Should().Contain("'verticalOffset'");
        Refusal(() => HostedSweepRules.Check(Wall("wall_sweep") with { Elevation = 1, Angle = 10 }, out _)).Message.Should().Contain("'angle'");
    }

    [Fact]
    public void Offsets_and_angle_are_finite_and_in_range()
    {
        HostedSweepRules.Check(Roof(Edges([1, 2, 3])) with { HorizontalOffset = 0.05, VerticalOffset = -0.05, Angle = 15, Flip = true }, out _);

        Refusal(() => HostedSweepRules.Check(Roof(Edges([1, 2, 3])) with { HorizontalOffset = double.PositiveInfinity }, out _)).Message.Should().Contain("horizontalOffset");
        Refusal(() => HostedSweepRules.Check(Roof(Edges([1, 2, 3])) with { VerticalOffset = 500 }, out _)).Message.Should().Contain("verticalOffset");
        Refusal(() => HostedSweepRules.Check(Roof(Edges([1, 2, 3])) with { Angle = 400 }, out _)).Message.Should().Contain("'angle'");
    }

    [Fact]
    public void The_closest_edge_within_the_tolerance_is_chosen()
    {
        EdgeChoice choice = HostedSweepRules.ChooseEdge([2.0, 0.12, 0.5], Tolerance, Tie);

        choice.Index.Should().Be(1);
        choice.Reason.Should().BeNull();
        choice.Closest.Should().Equal(1, 2, 0);
    }

    [Fact]
    public void Nothing_within_the_tolerance_is_refused_with_the_three_closest()
    {
        EdgeChoice choice = HostedSweepRules.ChooseEdge([2.0, 0.9, 0.5, 4.0], Tolerance, Tie);

        choice.Index.Should().Be(-1);
        choice.Reason.Should().Be(EdgeChoice.NoneWithin);
        choice.Closest.Should().Equal(2, 1, 0);
        HostedSweepRules.ChooseEdge([], Tolerance, Tie).Reason.Should().Be(EdgeChoice.NoneWithin);
    }

    [Fact]
    public void Two_edges_at_the_same_distance_within_a_millimetre_are_ambiguous()
    {
        HostedSweepRules.ChooseEdge([0.1, 0.1005, 0.5], Tolerance, Tie).Reason.Should().Be(EdgeChoice.Ambiguous);
        HostedSweepRules.ChooseEdge([0.1, 0.103, 0.5], Tolerance, Tie).Index.Should().Be(0, "3 mm apart is a choice");
        HostedSweepRules.ChooseEdge([0.1, 0.35], Tolerance, Tie).Index.Should().Be(0, "a second edge beyond the tolerance is not a rival");
    }

    [Fact]
    public void Edges_that_follow_each_other_make_one_run_in_order_and_the_others_one_each()
    {
        // Edge 0 and edge 2 meet at (10, 0, 0); edge 1 is alone.
        (double[], double[])[] ends = [([0, 0, 0], [10, 0, 0]), ([50, 0, 0], [60, 0, 0]), ([10, 0, 0], [10, 5, 0])];

        IReadOnlyList<IReadOnlyList<(int Edge, bool Reversed)>> runs = HostedSweepRules.Runs(ends, 0.002);

        runs.Should().HaveCount(2);
        runs[0].Should().Equal([(0, false), (2, false)]);
        runs[1].Should().Equal([(1, false)]);
    }

    [Fact]
    public void A_run_is_walked_end_to_end_whatever_the_direction_of_each_edge_and_the_order_given()
    {
        // The edges of a U, the middle one given first and the others turned the other way.
        (double[], double[])[] ends = [([10, 0, 0], [0, 0, 0]), ([10, 5, 0], [10, 0, 0]), ([0, 0, 0], [0, 5, 0])];

        IReadOnlyList<(int Edge, bool Reversed)> run = HostedSweepRules.Runs(ends, 0.002).Should().ContainSingle().Subject;

        run.Select(r => r.Edge).Should().Equal(1, 0, 2);
        run.Select(r => r.Reversed).Should().Equal(false, false, false);
    }

    [Fact]
    public void An_edge_walked_against_its_direction_is_marked_reversed_and_a_closed_loop_is_one_run()
    {
        // A square listed with mixed directions.
        (double[], double[])[] ends = [([0, 0, 0], [4, 0, 0]), ([4, 4, 0], [4, 0, 0]), ([4, 4, 0], [0, 4, 0]), ([0, 0, 0], [0, 4, 0])];

        IReadOnlyList<(int Edge, bool Reversed)> run = HostedSweepRules.Runs(ends, 0.002).Should().ContainSingle().Subject;

        run.Should().HaveCount(4);
        run.Select(r => r.Edge).Order().Should().Equal(0, 1, 2, 3);
        // Each edge starts where the one before ended.
        for (int i = 1; i < run.Count; i++)
        {
            double[] previousEnd = End(ends, run[i - 1]);
            double[] start = Start(ends, run[i]);
            HostedSweepRules.Distance(previousEnd, start).Should().BeLessThan(0.002);
        }
    }

    [Fact]
    public void Edges_that_only_nearly_touch_are_not_joined_beyond_the_tolerance()
    {
        (double[], double[])[] ends = [([0, 0, 0], [10, 0, 0]), ([10.01, 0, 0], [20, 0, 0])];

        HostedSweepRules.Runs(ends, 0.002).Should().HaveCount(2);
        HostedSweepRules.Runs(ends, 0.02).Should().ContainSingle();
    }

    private static double[] Start((double[] Start, double[] End)[] ends, (int Edge, bool Reversed) step) => step.Reversed ? ends[step.Edge].End : ends[step.Edge].Start;

    private static double[] End((double[] Start, double[] End)[] ends, (int Edge, bool Reversed) step) => step.Reversed ? ends[step.Edge].Start : ends[step.Edge].End;

    private static CreateHostedSweepRequest Roof(IReadOnlyList<HostedSweepEdgeInput>? edges) =>
        new() { Kind = "gutter", HostId = 1, TypeId = 2, Edges = edges };

    private static CreateHostedSweepRequest Wall(string kind) => new() { Kind = kind, HostId = 1, TypeId = 2 };

    private static HostedSweepEdgeInput[] Edges(params double[] near) => [Edge(near)];

    private static HostedSweepEdgeInput Edge(params double[] near) => new() { Near = near };

    private static BimproxyException Refusal(Action action)
    {
        BimproxyException error = Assert.Throws<BimproxyException>(action);
        error.Code.Should().Be("invalid_arguments");
        error.Hint.Should().NotBeNullOrWhiteSpace();
        return error;
    }
}
