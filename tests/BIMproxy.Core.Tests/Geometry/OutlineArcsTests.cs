// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Outlines with arcs and holes: what is accepted, what is refused before Revit sees it.</summary>
public sealed class OutlineArcsTests
{
    private const double Tolerance = 0.0008;

    // A 4 x 6 rectangle whose east side is a half circle of radius 3 centred on (4, 3): a D laid on its side.
    private static readonly List<IReadOnlyList<double>> DShape = Points([0, 0], [4, 0], [4, 6], [0, 6]);

    [Fact]
    public void A_d_shape_keeps_its_true_arc_and_has_the_area_and_perimeter_of_the_formula()
    {
        IReadOnlyList<OutlineEdge> edges = OutlineValidator.ValidateLoop(DShape, [Arc(2, 7, 3)], Tolerance);

        edges.Should().HaveCount(4);
        edges.Count(e => e.Arc is not null).Should().Be(1);
        Arc2D arc = edges[1].Arc!.Value;
        arc.Radius.Should().BeApproximately(3, 1e-9);
        arc.CenterX.Should().BeApproximately(4, 1e-9);
        arc.CenterY.Should().BeApproximately(3, 1e-9);
        Math.Abs(arc.SweepDegrees).Should().BeApproximately(180, 1e-6);
        OutlineValidator.SignedArea(OutlineValidator.ToPolygon(edges)).Should().BeApproximately(24 + (9 * Math.PI / 2), 0.01);
        OutlineValidator.PerimeterMetres(edges).Should().BeApproximately(4 + 6 + 4 + (3 * Math.PI), 1e-9);
    }

    [Fact]
    public void The_polygon_of_an_arc_stays_within_one_millimetre_of_it()
    {
        IReadOnlyList<OutlineEdge> edges = OutlineValidator.ValidateLoop(DShape, [Arc(2, 7, 3)], Tolerance);

        IReadOnlyList<Point2D> polygon = OutlineValidator.ToPolygon(edges);

        polygon.Count.Should().BeGreaterThan(20);
        for (int i = 0; i < polygon.Count; i++)
        {
            Point2D a = polygon[i];
            Point2D b = polygon[(i + 1) % polygon.Count];
            if (a.X >= 4 && b.X >= 4 && (a.Y > 0 && a.Y < 6))
            {
                double middleX = (a.X + b.X) / 2;
                double middleY = (a.Y + b.Y) / 2;
                double fromCentre = Math.Sqrt(((middleX - 4) * (middleX - 4)) + ((middleY - 3) * (middleY - 3)));
                (3 - fromCentre).Should().BeLessThan(0.001 + 1e-9, "the chord is closer to the circle than the chord error");
            }
        }
    }

    [Fact]
    public void A_circle_is_two_points_and_two_arcs_and_one_arc_alone_is_refused()
    {
        IReadOnlyList<OutlineEdge> circle = OutlineValidator.ValidateLoop(Points([0, 0], [4, 0]), [Arc(1, 2, 2), Arc(2, 2, -2)], Tolerance);

        circle.Should().HaveCount(2);
        Math.Abs(OutlineValidator.SignedArea(OutlineValidator.ToPolygon(circle))).Should().BeApproximately(4 * Math.PI, 0.02);
        OutlineValidator.PerimeterMetres(circle).Should().BeApproximately(4 * Math.PI, 1e-9);

        Refusal(() => OutlineValidator.ValidateLoop(Points([0, 0], [4, 0]), [Arc(1, 2, 2)], Tolerance)).Message.Should().Contain("at least 3");
        Refusal(() => OutlineValidator.ValidateLoop(Points([0, 0], [4, 0]), null, Tolerance)).Message.Should().Contain("at least 3");
    }

    [Fact]
    public void An_arc_that_runs_into_another_edge_is_refused_with_both_edges_named()
    {
        // The arc of the top edge dips to y = -0.5, through the bottom edge of the 6 m square.
        BimproxyException error = Refusal(() => OutlineValidator.ValidateLoop(Points([0, 0], [6, 0], [6, 6], [0, 6]), [Arc(3, 3, -0.5)], Tolerance));

        error.Message.Should().Contain("crosses itself");
        error.Message.Should().MatchRegex("edge 1 crosses edge 3");
    }

    [Fact]
    public void An_arc_bulging_out_is_accepted_and_the_same_arc_bulging_in_is_too_while_it_stays_inside()
    {
        OutlineValidator.ValidateLoop(Points([0, 0], [6, 0], [6, 6], [0, 6]), [Arc(1, 3, -2)], Tolerance).Should().HaveCount(4);
        OutlineValidator.ValidateLoop(Points([0, 0], [6, 0], [6, 6], [0, 6]), [Arc(1, 3, 2)], Tolerance).Should().HaveCount(4);
    }

    [Theory]
    [InlineData(1, 3, 0, "on the line between its ends", "1")]
    [InlineData(1, 0, 0, "on one of its ends", "1")]
    [InlineData(5, 3, 1, "segment 5", "5")]
    [InlineData(0, 3, 1, "segment 0", "0")]
    public void A_bad_arc_is_refused_with_its_segment_in_the_details(int segment, double x, double y, string expected, string detail)
    {
        BimproxyException error = Refusal(() => OutlineValidator.ValidateLoop(Points([0, 0], [6, 0], [6, 6], [0, 6]), [Arc(segment, x, y)], Tolerance));

        error.Message.Should().Contain(expected);
        error.Details!["segment"].Value.Should().Be(detail);
    }

    [Fact]
    public void Two_arcs_on_one_segment_and_a_through_that_is_not_finite_are_refused()
    {
        Refusal(() => OutlineValidator.ValidateLoop(DShape, [Arc(2, 7, 3), Arc(2, 8, 3)], Tolerance)).Message.Should().Contain("two arcs on segment 2");
        Refusal(() => OutlineValidator.ValidateLoop(DShape, [Arc(2, double.NaN, 3)], Tolerance)).Message.Should().Contain("not a finite point");
    }

    [Fact]
    public void A_loop_without_arcs_behaves_as_the_plain_validation()
    {
        OutlineValidator.ValidateLoop(Points([0, 0], [10, 0], [10, 8], [0, 8], [0, 0]), null, Tolerance).Should().HaveCount(4);
        Refusal(() => OutlineValidator.ValidateLoop(Points([0, 0], [4, 4], [4, 0], [0, 4]), null, Tolerance)).Message.Should().Contain("edge 1 crosses edge 3");
        Refusal(() => OutlineValidator.ValidateLoop(Points([0, 0], [5, 0], [10, 0]), null, Tolerance)).Message.Should().Contain("flat");
    }

    [Fact]
    public void A_round_hole_inside_the_outline_is_accepted()
    {
        IReadOnlyList<Point2D> outer = Square(0, 0, 10);
        IReadOnlyList<Point2D> hole = OutlineValidator.ToPolygon(OutlineValidator.ValidateLoop(Points([4, 5], [6, 5]), [Arc(1, 5, 6), Arc(2, 5, 4)], Tolerance));

        Action check = () => OutlineValidator.ValidateHoles(outer, [hole], Tolerance);

        check.Should().NotThrow();
    }

    [Fact]
    public void A_hole_outside_the_outline_is_refused()
    {
        Refusal(() => OutlineValidator.ValidateHoles(Square(0, 0, 10), [Square(20, 20, 2)], Tolerance)).Message.Should().Contain("outside the outer outline");
    }

    [Fact]
    public void A_hole_that_crosses_or_touches_the_outline_is_refused()
    {
        Refusal(() => OutlineValidator.ValidateHoles(Square(0, 0, 10), [Square(9, 4, 2)], Tolerance)).Message.Should().Contain("touches or crosses");
        Refusal(() => OutlineValidator.ValidateHoles(Square(0, 0, 10), [Square(0, 4, 2)], Tolerance)).Message.Should().Contain("touches or crosses");
    }

    [Fact]
    public void Two_holes_that_touch_or_overlap_or_nest_are_refused_and_two_apart_are_accepted()
    {
        IReadOnlyList<Point2D> outer = Square(0, 0, 10);

        Refusal(() => OutlineValidator.ValidateHoles(outer, [Square(2, 2, 2), Square(4, 2, 2)], Tolerance)).Message.Should().Contain("touch or overlap").And.Contain("numbers 1 and 2");
        Refusal(() => OutlineValidator.ValidateHoles(outer, [Square(2, 2, 2), Square(3, 3, 2)], Tolerance)).Message.Should().Contain("touch or overlap");
        Refusal(() => OutlineValidator.ValidateHoles(outer, [Square(2, 2, 6), Square(4, 4, 1)], Tolerance)).Message.Should().Contain("touch or overlap");
        OutlineValidator.ValidateHoles(outer, [Square(2, 2, 2), Square(5, 2, 2)], Tolerance);
    }

    [Fact]
    public void A_hole_inside_a_concave_outline_is_judged_against_the_real_shape()
    {
        // An L: the notch (5..10, 5..10) is outside.
        IReadOnlyList<Point2D> outer = [new(0, 0), new(10, 0), new(10, 5), new(5, 5), new(5, 10), new(0, 10)];

        OutlineValidator.ValidateHoles(outer, [Square(1, 1, 2)], Tolerance);
        Refusal(() => OutlineValidator.ValidateHoles(outer, [Square(6, 6, 2)], Tolerance)).Message.Should().Contain("outside");
    }

    private static IReadOnlyList<Point2D> Square(double x, double y, double side) =>
        [new(x, y), new(x + side, y), new(x + side, y + side), new(x, y + side)];

    private static WallArcInput Arc(int segment, double x, double y) => new() { Segment = segment, Through = new PlanPoint(x, y) };

    private static List<IReadOnlyList<double>> Points(params double[][] points) => [.. points];

    private static BimproxyException Refusal(Action action)
    {
        BimproxyException error = Assert.Throws<BimproxyException>(action);
        error.Code.Should().Be("invalid_arguments");
        error.Hint.Should().NotBeNullOrWhiteSpace();
        return error;
    }
}
