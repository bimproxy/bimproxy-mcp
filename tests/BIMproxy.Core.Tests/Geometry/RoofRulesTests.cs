// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Roofs: the slope of each edge, the extrusion arguments, the faces read back.</summary>
public sealed class RoofRulesTests
{
    private const double Tolerance = 0.0008;

    [Fact]
    public void Without_edges_every_edge_takes_the_root_slope_and_a_flat_roof_has_none()
    {
        RoofRules.PlanEdges(null, 4, 20).Select(p => (p.Segment, p.SlopeDegrees)).Should().Equal((1, 20.0), (2, 20.0), (3, 20.0), (4, 20.0));
        RoofRules.PlanEdges(null, 4, 0).Should().BeEmpty();
        RoofRules.PlanEdges(null, 4, null).Should().BeEmpty();
    }

    [Fact]
    public void With_edges_only_the_named_ones_slope_each_with_its_own_slope_or_the_root_one()
    {
        IReadOnlyList<RoofEdgePlan> plan = RoofRules.PlanEdges([Edge(3, 10), Edge(1, null, 0.4)], 4, 25);

        plan.Select(p => (p.Segment, p.SlopeDegrees, p.OverhangMetres)).Should().Equal((1, 25.0, 0.4), (3, 10.0, (double?)null));
    }

    [Fact]
    public void A_mono_pitch_is_one_named_edge_and_a_gable_two_opposite_ones()
    {
        RoofRules.PlanEdges([Edge(1, 10)], 4, null).Should().ContainSingle().Which.Segment.Should().Be(1);
        RoofRules.PlanEdges([Edge(1, 30), Edge(3, 30)], 4, null).Select(p => p.Segment).Should().Equal(1, 3);
    }

    [Theory]
    [InlineData(5, 10.0, "segment 5")]
    [InlineData(0, 10.0, "segment 0")]
    [InlineData(1, 0.0, "above 0")]
    [InlineData(1, 71.0, "above 0")]
    [InlineData(1, double.NaN, "above 0")]
    public void An_edge_out_of_the_outline_or_with_a_slope_out_of_range_is_refused_with_a_hint(int segment, double slope, string text)
    {
        BimproxyException error = Refusal(() => RoofRules.PlanEdges([Edge(segment, slope)], 4, null));

        error.Message.Should().Contain(text);
        error.Hint.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void An_edge_named_twice_an_edge_without_slope_and_an_empty_list_are_refused()
    {
        Refusal(() => RoofRules.PlanEdges([Edge(1, 10), Edge(1, 20)], 4, null)).Message.Should().Contain("twice");
        Refusal(() => RoofRules.PlanEdges([Edge(1, null)], 4, null)).Message.Should().Contain("above 0");
        Refusal(() => RoofRules.PlanEdges([], 4, 10)).Message.Should().Contain("1 to 200");
        Refusal(() => RoofRules.PlanEdges([Edge(1, 10, double.PositiveInfinity)], 4, null)).Message.Should().Contain("overhang");
        Refusal(() => RoofRules.PlanEdges(null, 4, 75)).Message.Should().Contain("between 0 and 70");
    }

    [Fact]
    public void Revit_slope_is_a_ratio_and_the_degrees_come_back()
    {
        RoofRules.ToRatio(45).Should().BeApproximately(1, 1e-12);
        RoofRules.FromRatio(0.5).Should().BeApproximately(26.565, 0.001);
        RoofRules.FromRatio(RoofRules.ToRatio(8)).Should().BeApproximately(8, 1e-9);
    }

    [Fact]
    public void Kind_is_footprint_by_default_and_anything_else_than_the_two_values_is_refused()
    {
        RoofRules.IsExtrusion(null).Should().BeFalse();
        RoofRules.IsExtrusion("footprint").Should().BeFalse();
        RoofRules.IsExtrusion("extrusion").Should().BeTrue();
        Refusal(() => RoofRules.IsExtrusion("Extrusion")).Message.Should().Contain("'kind'");
    }

    [Fact]
    public void An_extrusion_with_footprint_arguments_is_refused_naming_the_argument()
    {
        (string Name, CreateRoofRequest Request)[] cases =
        [
            ("edges", Extrusion() with { Edges = [Edge(1, 10)] }),
            ("outline", Extrusion() with { Outline = [[0, 0], [1, 0], [1, 1]] }),
            ("wallIds", Extrusion() with { WallIds = [1, 2, 3] }),
            ("holes", Extrusion() with { Holes = [] }),
            ("slopeDegrees", Extrusion() with { SlopeDegrees = 10 }),
            ("offset", Extrusion() with { Offset = 1 }),
        ];

        foreach ((string name, CreateRoofRequest request) in cases)
        {
            BimproxyException error = Refusal(() => RoofRules.CheckKindArguments(request));
            error.Message.Should().Contain("'" + name + "'", name);
            error.Hint.Should().Contain("profile");
        }
    }

    [Fact]
    public void An_extrusion_needs_profile_line_start_and_end()
    {
        RoofRules.CheckKindArguments(Extrusion());

        foreach (CreateRoofRequest incomplete in new[] { Extrusion() with { Profile = null }, Extrusion() with { Line = null }, Extrusion() with { Start = null }, Extrusion() with { End = null } })
        {
            Refusal(() => RoofRules.CheckKindArguments(incomplete)).Message.Should().Contain("needs 'profile', 'line', 'start' and 'end'");
        }
    }

    [Fact]
    public void A_footprint_roof_with_extrusion_arguments_or_edges_on_wall_ids_is_refused()
    {
        CreateRoofRequest footprint = new() { LevelId = 1, Outline = [[0, 0], [1, 0], [1, 1]] };
        RoofRules.CheckKindArguments(footprint);

        Refusal(() => RoofRules.CheckKindArguments(footprint with { Profile = [[0, 0], [1, 1]] })).Message.Should().Contain("'profile'");
        Refusal(() => RoofRules.CheckKindArguments(footprint with { Line = [[0, 0], [1, 0]] })).Message.Should().Contain("'line'");
        Refusal(() => RoofRules.CheckKindArguments(footprint with { Start = 0 })).Message.Should().Contain("'start'");
        Refusal(() => RoofRules.CheckKindArguments(new CreateRoofRequest { LevelId = 1, WallIds = [1, 2, 3], Edges = [Edge(1, 10)] })).Message.Should().Contain("'edges'");
    }

    [Fact]
    public void The_line_gives_a_unit_direction_and_a_length_and_two_equal_points_are_refused()
    {
        (double dx, double dy, double length) = RoofRules.ReadLine([[24, 0], [24, 12]], Tolerance);

        (dx, dy, length).Should().Be((0.0, 1.0, 12.0));
        Refusal(() => RoofRules.ReadLine([[1, 1], [1, 1]], Tolerance)).Message.Should().Contain("same point");
        Refusal(() => RoofRules.ReadLine([[1, 1]], Tolerance)).Message.Should().Contain("two points");
        Refusal(() => RoofRules.ReadLine([[1, 1], [double.NaN, 2]], Tolerance)).Message.Should().Contain("two points");
        Refusal(() => RoofRules.ReadLine(null, Tolerance)).Message.Should().Contain("two points");
    }

    [Fact]
    public void The_extent_is_ordered_and_an_extrusion_without_depth_is_refused()
    {
        RoofRules.ReadExtent(0, 16, Tolerance).Should().Be((0.0, 16.0));
        RoofRules.ReadExtent(16, -2, Tolerance).Should().Be((-2.0, 16.0));
        Refusal(() => RoofRules.ReadExtent(3, 3, Tolerance)).Message.Should().Contain("no depth");
        Refusal(() => RoofRules.ReadExtent(0, double.NaN, Tolerance)).Message.Should().Contain("finite");
    }

    [Fact]
    public void A_v_a_flat_run_and_a_single_line_are_valid_open_profiles()
    {
        OutlineValidator.ValidateChain([[0, 4.5], [6, 3.6], [12, 4.5]], null, Tolerance).Should().HaveCount(2);
        OutlineValidator.ValidateChain([[0, 3], [12, 3]], null, Tolerance).Should().ContainSingle();
        OutlineValidator.ValidateChain([[0, 3], [6, 6], [12, 3]], null, Tolerance).Should().HaveCount(2);
    }

    [Fact]
    public void A_profile_with_an_arc_keeps_the_true_arc()
    {
        // A half circle of radius 6 from (0, 0) to (12, 0), through (6, 6).
        IReadOnlyList<OutlineEdge> edges = OutlineValidator.ValidateChain([[0, 0], [12, 0]], [Arc(1, 6, 6)], Tolerance);

        edges.Should().ContainSingle();
        edges[0].Arc!.Value.Radius.Should().BeApproximately(6, 1e-9);
        Math.Abs(edges[0].Arc!.Value.SweepDegrees).Should().BeApproximately(180, 1e-6);
    }

    [Fact]
    public void A_closed_profile_is_refused_and_so_are_the_other_unusable_ones()
    {
        Refusal(() => OutlineValidator.ValidateChain([[0, 0], [6, 3], [12, 0], [0, 0]], null, Tolerance)).Message.Should().Contain("closed");
        Refusal(() => OutlineValidator.ValidateChain([[0, 0]], null, Tolerance)).Message.Should().Contain("at least 2");
        Refusal(() => OutlineValidator.ValidateChain(null, null, Tolerance)).Message.Should().Contain("at least 2");
        Refusal(() => OutlineValidator.ValidateChain([[0, 0], [0, 0]], null, Tolerance)).Message.Should().Contain("too close");
        Refusal(() => OutlineValidator.ValidateChain([[0, 0], [6, double.NaN]], null, Tolerance)).Message.Should().Contain("[along, up]");
        Refusal(() => OutlineValidator.ValidateChain([.. Enumerable.Range(0, 201).Select(i => new double[] { i, i % 2 })], null, Tolerance)).Message.Should().Contain("more than 200");
    }

    [Fact]
    public void A_profile_that_crosses_itself_or_runs_into_its_arc_is_refused_with_both_segments_named()
    {
        BimproxyException bow = Refusal(() => OutlineValidator.ValidateChain([[0, 0], [10, 10], [10, 0], [0, 10]], null, Tolerance));
        bow.Message.Should().Contain("crosses itself").And.Contain("segment 1 crosses segment 3");

        // The arc of segment 1 bulges up to y = 5 and the last segment cuts it.
        Refusal(() => OutlineValidator.ValidateChain([[0, 0], [10, 0], [5, 8]], [Arc(1, 5, 5)], Tolerance)).Message.Should().Contain("crosses itself");
    }

    [Fact]
    public void An_arc_of_the_profile_on_a_missing_segment_is_refused()
    {
        Refusal(() => OutlineValidator.ValidateChain([[0, 0], [6, 3], [12, 0]], [Arc(3, 6, 6)], Tolerance)).Message.Should().Contain("segment 3");
    }

    [Fact]
    public void A_segment_slope_is_its_angle_to_the_level_whatever_its_direction()
    {
        static double Slope(double ax, double ay, double bx, double by) => RoofRules.SegmentSlopeDegrees(new OutlineEdge(new Point2D(ax, ay), new Point2D(bx, by)));

        Slope(0, 4.5, 6, 3.656755).Should().BeApproximately(8.0, 1e-3, "the facts of the school: 8 degrees to the valley");
        Slope(6, 3.656755, 0, 4.5).Should().BeApproximately(8.0, 1e-3);
        Slope(0, 3, 12, 3).Should().Be(0);
        Slope(0, 0, 0, 3).Should().Be(90);
    }

    [Fact]
    public void Top_faces_are_the_planar_faces_that_face_up_largest_first_with_their_elevations()
    {
        FaceSummary[] faces =
        [
            Plane(10, 8, [0, -0.139, 0.990], 3.657, 4.5),
            Plane(40, 8, [0, 0.139, 0.990], 3.657, 4.5),
            Plane(50, 8, [0, 0.139, -0.990], 3.3, 4.2),
            Plane(2, 90, [1, 0, 0], 3.3, 4.5),
            new FaceSummary(FaceKinds.Cylinder, 99, 0, 1, Radius: 1),
        ];

        IReadOnlyList<RoofFaceResult> top = RoofRules.TopFaces(faces);

        top.Select(f => (f.Area, f.ZMin, f.ZMax, f.SlopeDegrees)).Should().Equal((40.0, 3.657, 4.5, 8.0), (10.0, 3.657, 4.5, 8.0));
    }

    [Fact]
    public void No_more_than_twenty_top_faces_are_returned()
    {
        IEnumerable<FaceSummary> many = Enumerable.Range(1, 30).Select(i => Plane(i, 0, [0, 0, 1], 4, 4));

        RoofRules.TopFaces(many).Should().HaveCount(RoofRules.MaxTopFaces);
        RoofRules.TopFaces(many)[0].Area.Should().Be(30);
    }

    [Fact]
    public void A_slope_asked_and_not_read_is_listed_within_a_tenth_of_a_degree()
    {
        RoofRules.SlopesNotObtained([10, 20], [10.05, 20.4]).Should().Equal(20);
        RoofRules.SlopesNotObtained([8, 8, 8], [8.0]).Should().BeEmpty();
        RoofRules.SlopesNotObtained([8], []).Should().Equal(8);
        RoofRules.SlopesNotObtained([], [3]).Should().BeEmpty();
    }

    private static RoofEdgeInput Edge(int segment, double? slope, double? overhang = null) => new() { Segment = segment, SlopeDegrees = slope, Overhang = overhang };

    private static WallArcInput Arc(int segment, double along, double up) => new() { Segment = segment, Through = new PlanPoint(along, up) };

    private static CreateRoofRequest Extrusion() =>
        new() { LevelId = 1, Kind = "extrusion", Profile = [[0, 4.5], [6, 3.6], [12, 4.5]], Line = [[24, 0], [24, 12]], Start = 0, End = 16 };

    private static FaceSummary Plane(double area, double slope, double[] normal, double zMin, double zMax) =>
        new(FaceKinds.Plane, area, zMin, zMax, Origin: [0, 0, 0], Normal: normal, SlopeDegrees: slope);

    private static BimproxyException Refusal(Action action)
    {
        BimproxyException error = Assert.Throws<BimproxyException>(action);
        error.Code.Should().Be("invalid_arguments");
        return error;
    }
}
