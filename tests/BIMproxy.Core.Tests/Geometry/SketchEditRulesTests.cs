// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>edit_sketch: arguments by kind of element, slope of named edges, wall profile, matching of the edges.</summary>
public sealed class SketchEditRulesTests
{
    private const double Tolerance = 0.001;
    private static readonly double[][] Square = [[0, 0], [4, 0], [4, 4], [0, 4]];

    [Fact]
    public void A_floor_or_a_roof_needs_an_outline_and_a_wall_needs_a_profile()
    {
        SketchEditRules.CheckArguments(new EditSketchRequest { Id = 1, Outline = Square }, SketchEditTarget.Outline);
        SketchEditRules.CheckArguments(new EditSketchRequest { Id = 1, Outline = Square, Edges = [Edge(1, 10)] }, SketchEditTarget.FootprintRoof);
        SketchEditRules.CheckArguments(new EditSketchRequest { Id = 1, Profile = [new(0, 0), new(4, 0), new(4, 3)] }, SketchEditTarget.WallProfile);

        Refusal(() => SketchEditRules.CheckArguments(new EditSketchRequest { Id = 1 }, SketchEditTarget.Outline)).Message.Should().Contain("'outline' is required");
        Refusal(() => SketchEditRules.CheckArguments(new EditSketchRequest { Id = 1 }, SketchEditTarget.WallProfile)).Message.Should().Contain("needs a 'profile'");
    }

    [Fact]
    public void An_argument_of_another_kind_of_element_is_refused_naming_it()
    {
        (string Name, EditSketchRequest Request, SketchEditTarget Target)[] cases =
        [
            ("profile", new EditSketchRequest { Id = 1, Outline = Square, Profile = [new(0, 0), new(1, 0), new(1, 1)] }, SketchEditTarget.Outline),
            ("edges", new EditSketchRequest { Id = 1, Outline = Square, Edges = [Edge(1, 10)] }, SketchEditTarget.Outline),
            ("outline", new EditSketchRequest { Id = 1, Outline = Square, Profile = [new(0, 0), new(1, 0), new(1, 1)] }, SketchEditTarget.WallProfile),
            ("arcs", new EditSketchRequest { Id = 1, Arcs = [], Profile = [new(0, 0), new(1, 0), new(1, 1)] }, SketchEditTarget.WallProfile),
            ("holes", new EditSketchRequest { Id = 1, Holes = [], Profile = [new(0, 0), new(1, 0), new(1, 1)] }, SketchEditTarget.WallProfile),
            ("edges", new EditSketchRequest { Id = 1, Edges = [Edge(1, 10)], Profile = [new(0, 0), new(1, 0), new(1, 1)] }, SketchEditTarget.WallProfile),
        ];

        foreach ((string name, EditSketchRequest request, SketchEditTarget target) in cases)
        {
            BimproxyException error = Refusal(() => SketchEditRules.CheckArguments(request, target));
            error.Message.Should().Contain("'" + name + "'", name);
            error.Hint.Should().NotBeNullOrWhiteSpace(name);
        }
    }

    [Fact]
    public void Named_edges_set_a_slope_and_zero_takes_it_off_the_others_are_not_in_the_plan()
    {
        IReadOnlyList<RoofEdgePlan> plan = SketchEditRules.PlanSlopes([Edge(3, 0), Edge(1, 12.5)], 4);

        plan.Select(p => (p.Segment, p.SlopeDegrees)).Should().Equal((1, 12.5), (3, 0.0));
        SketchEditRules.PlanSlopes(null, 4).Should().BeEmpty();
    }

    [Theory]
    [InlineData(5, 10.0, "segment 5")]
    [InlineData(0, 10.0, "segment 0")]
    [InlineData(1, 71.0, "between 0 and 70")]
    [InlineData(1, -1.0, "between 0 and 70")]
    [InlineData(1, double.NaN, "between 0 and 70")]
    public void An_edge_out_of_the_outline_or_with_a_slope_out_of_range_is_refused(int segment, double slope, string text)
    {
        BimproxyException error = Refusal(() => SketchEditRules.PlanSlopes([Edge(segment, slope)], 4));

        error.Message.Should().Contain(text);
    }

    [Fact]
    public void An_edge_without_slope_named_twice_with_an_overhang_or_an_empty_list_is_refused()
    {
        Refusal(() => SketchEditRules.PlanSlopes([Edge(1, null)], 4)).Message.Should().Contain("must be given");
        Refusal(() => SketchEditRules.PlanSlopes([Edge(1, 10), Edge(1, 20)], 4)).Message.Should().Contain("twice");
        Refusal(() => SketchEditRules.PlanSlopes([new RoofEdgeInput { Segment = 1, SlopeDegrees = 10, Overhang = 0.5 }], 4)).Message.Should().Contain("overhang");
        Refusal(() => SketchEditRules.PlanSlopes([], 4)).Message.Should().Contain("1 to 200");
    }

    [Fact]
    public void A_wall_profile_is_read_as_along_and_up_with_the_ends_kept_on_the_wall()
    {
        IReadOnlyList<Point2D> profile = SketchEditRules.ReadWallProfile([new(0, 0), new(6.0004, 0), new(6, 3), new(3, 4.5), new(0, 3)], 6, Tolerance);

        profile.Should().HaveCount(5);
        profile[1].X.Should().Be(6, "an end a hair beyond the wall is brought back onto it");
        profile[3].Should().Be(new Point2D(3, 4.5));
    }

    [Fact]
    public void A_wall_profile_that_does_not_fit_is_refused_with_a_hint()
    {
        PlanPoint[] crossing = [new(0, 0), new(4, 4), new(4, 0), new(0, 4)];
        PlanPoint[] flat = [new(0, 0), new(2, 0), new(4, 0)];
        PlanPoint[] outside = [new(0, 0), new(7, 0), new(7, 3)];
        PlanPoint[] twice = [new(0, 0), new(0, 0), new(4, 3)];
        PlanPoint[] two = [new(0, 0), new(4, 0)];

        Refusal(() => SketchEditRules.ReadWallProfile(crossing, 6, Tolerance)).Message.Should().Contain("crosses itself");
        Refusal(() => SketchEditRules.ReadWallProfile(flat, 6, Tolerance)).Message.Should().Contain("no area");
        Refusal(() => SketchEditRules.ReadWallProfile(outside, 6, Tolerance)).Message.Should().Contain("outside the wall");
        Refusal(() => SketchEditRules.ReadWallProfile(twice, 6, Tolerance)).Message.Should().Contain("same");
        Refusal(() => SketchEditRules.ReadWallProfile(two, 6, Tolerance)).Message.Should().Contain("3 to 200");
        Refusal(() => SketchEditRules.ReadWallProfile(null, 6, Tolerance)).Hint.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void An_edge_with_the_same_two_ends_is_unchanged_whichever_way_it_runs()
    {
        EdgeShape[] old = [Line(0, 0, 4, 0), Line(4, 0, 4, 4), Line(4, 4, 0, 4), Line(0, 4, 0, 0)];
        EdgeShape[] edited = [Line(0, 0, 4, 0), Line(4, 4, 4, 0), Line(4, 4, 0, 4), Line(0, 4, 0, 0.0005)];

        IReadOnlyList<EdgeMatch> matches = SketchEditRules.MatchEdges(old, edited, Tolerance);

        matches.Select(m => (m.OldIndex, m.Unchanged)).Should().Equal((0, true), (1, true), (2, true), (3, true));
    }

    [Fact]
    public void Widening_a_rectangle_gives_the_moved_edge_and_the_two_extended_ones_the_slope_of_the_edge_they_replace()
    {
        // The west edge (old 3) moves 1.2 m west; the south and north edges (old 0 and 2) are extended on the same lines.
        EdgeShape[] old = [Line(0, 0, 24, 0), Line(24, 0, 24, 12), Line(24, 12, 0, 12), Line(0, 12, 0, 0)];
        EdgeShape[] edited = [Line(-1.2, 0, 24, 0), Line(24, 0, 24, 12), Line(24, 12, -1.2, 12), Line(-1.2, 12, -1.2, 0)];

        IReadOnlyList<EdgeMatch> matches = SketchEditRules.MatchEdges(old, edited, Tolerance);

        matches.Select(m => m.OldIndex).Should().Equal(0, 1, 2, 3);
        matches.Select(m => m.Unchanged).Should().Equal(false, true, false, false);
    }

    [Fact]
    public void An_edge_that_replaces_nothing_has_no_origin_and_an_old_edge_is_given_once()
    {
        EdgeShape[] old = [Line(0, 0, 4, 0), Line(4, 0, 4, 4), Line(4, 4, 0, 4), Line(0, 4, 0, 0)];

        // A triangle on the south edge: the two new edges are not parallel to any old edge that is free.
        EdgeShape[] triangle = [Line(0, 0, 4, 0), Line(4, 0, 2, 3), Line(2, 3, 0, 0)];
        IReadOnlyList<EdgeMatch> matches = SketchEditRules.MatchEdges(old, triangle, Tolerance);

        matches[0].Should().Be(new EdgeMatch(0, true));
        matches[1].OldIndex.Should().BeNull();
        matches[2].OldIndex.Should().BeNull();
    }

    [Fact]
    public void An_arc_takes_the_slope_of_an_arc_never_of_a_line()
    {
        EdgeShape[] old = [Line(0, 0, 4, 0), Arc(4, 0, 4, 4, 5, 2)];
        EdgeShape[] edited = [Line(0, 0, 4, 0), Arc(4, 0, 4, 4, 5.5, 2)];

        IReadOnlyList<EdgeMatch> matches = SketchEditRules.MatchEdges(old, edited, Tolerance);

        matches[0].Should().Be(new EdgeMatch(0, true));
        matches[1].Should().Be(new EdgeMatch(1, false), "same ends, but the arc bulges further: changed, still the same arc");
        SketchEditRules.MatchEdges([Line(0, 0, 4, 0)], [Arc(0, 0, 4, 0, 2, 1)], Tolerance)[0].OldIndex.Should().BeNull();
    }

    private static EdgeShape Line(double x1, double y1, double x2, double y2) =>
        new(new Point2D(x1, y1), new Point2D(x2, y2), new Point2D((x1 + x2) / 2, (y1 + y2) / 2), IsArc: false);

    private static EdgeShape Arc(double x1, double y1, double x2, double y2, double mx, double my) =>
        new(new Point2D(x1, y1), new Point2D(x2, y2), new Point2D(mx, my), IsArc: true);

    private static RoofEdgeInput Edge(int segment, double? slope) => new() { Segment = segment, SlopeDegrees = slope };

    private static BimproxyException Refusal(Action action)
    {
        BimproxyException error = Assert.Throws<BimproxyException>(action);
        error.Code.Should().Be("invalid_arguments");
        return error;
    }
}
