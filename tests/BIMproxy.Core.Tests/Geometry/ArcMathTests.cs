// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class ArcMathTests
{
    [Fact]
    public void A_quarter_circle_through_its_middle_is_counterclockwise_with_the_centre_the_radius_and_the_sweep()
    {
        // The rounded low wall of the school model: centre (30, 20), radius 4, from -90 to 0 degrees.
        double c = Math.Cos(-Math.PI / 4);

        bool ok = ArcMath.TryThroughPoints((30, 16), (30 + (4 * c), 20 - (4 * c)), (34, 20), out Arc2D arc, out ArcFailure failure);

        ok.Should().BeTrue();
        failure.Should().Be(ArcFailure.None);
        arc.CenterX.Should().BeApproximately(30, 1e-9);
        arc.CenterY.Should().BeApproximately(20, 1e-9);
        arc.Radius.Should().BeApproximately(4, 1e-9);
        arc.StartAngleDegrees.Should().BeApproximately(-90, 1e-9);
        arc.EndAngleDegrees.Should().BeApproximately(0, 1e-9);
        arc.SweepDegrees.Should().BeApproximately(90, 1e-9);
        arc.IsCounterclockwise.Should().BeTrue();
        arc.LengthMetres.Should().BeApproximately(2 * Math.PI, 1e-9);
    }

    [Fact]
    public void The_same_ends_through_the_far_side_are_clockwise_and_the_long_way()
    {
        // From (30, 16) to (34, 20) through (26, 20): 270 degrees clockwise, ending at -360.
        bool ok = ArcMath.TryThroughPoints((30, 16), (26, 20), (34, 20), out Arc2D arc, out _);

        ok.Should().BeTrue();
        arc.CenterX.Should().BeApproximately(30, 1e-9);
        arc.CenterY.Should().BeApproximately(20, 1e-9);
        arc.StartAngleDegrees.Should().BeApproximately(-90, 1e-9);
        arc.SweepDegrees.Should().BeApproximately(-270, 1e-9);
        arc.IsCounterclockwise.Should().BeFalse();
        arc.EndAngleDegrees.Should().BeApproximately(-360, 1e-9);
    }

    [Fact]
    public void A_half_circle_has_a_sweep_of_180_degrees_whichever_side_the_middle_point_is()
    {
        ArcMath.TryThroughPoints((0, 0), (5, 5), (10, 0), out Arc2D above, out _).Should().BeTrue();
        ArcMath.TryThroughPoints((0, 0), (5, -5), (10, 0), out Arc2D below, out _).Should().BeTrue();

        above.Radius.Should().BeApproximately(5, 1e-9);
        above.SweepDegrees.Should().BeApproximately(-180, 1e-9);
        below.SweepDegrees.Should().BeApproximately(180, 1e-9);
        above.LengthMetres.Should().BeApproximately(5 * Math.PI, 1e-9);
    }

    [Fact]
    public void The_middle_point_of_an_arc_lies_on_it_halfway()
    {
        ArcMath.TryThroughPoints((0, 0), (3, 1), (10, 0), out Arc2D arc, out _).Should().BeTrue();

        (double x, double y) = arc.MidPoint;

        Math.Sqrt(Math.Pow(x - arc.CenterX, 2) + Math.Pow(y - arc.CenterY, 2)).Should().BeApproximately(arc.Radius, 1e-9);
        x.Should().BeApproximately(5, 1e-9, "the half way point of a symmetric chord sits on its bisector");
    }

    [Fact]
    public void An_arc_far_from_the_origin_keeps_its_precision()
    {
        ArcMath.TryThroughPoints((8000, 8000), (8000 + (3 * Math.Cos(-Math.PI / 4)), 8003 - (3 * Math.Cos(-Math.PI / 4))), (8003, 8003), out Arc2D arc, out _).Should().BeTrue();

        arc.Radius.Should().BeApproximately(3, 1e-7);
        arc.CenterX.Should().BeApproximately(8000, 1e-7);
        arc.CenterY.Should().BeApproximately(8003, 1e-7);
    }

    [Fact]
    public void Three_points_on_a_line_are_refused_as_collinear_even_when_the_middle_one_is_outside_the_ends()
    {
        ArcMath.TryThroughPoints((0, 0), (5, 0), (10, 0), out _, out ArcFailure inside).Should().BeFalse();
        ArcMath.TryThroughPoints((0, 0), (15, 0), (10, 0), out _, out ArcFailure outside).Should().BeFalse();

        inside.Should().Be(ArcFailure.Collinear);
        outside.Should().Be(ArcFailure.Collinear);
    }

    [Fact]
    public void An_arc_flatter_than_the_largest_radius_is_collinear()
    {
        // Sagitta of 1 mm on a 20 m chord: radius 50 km.
        ArcMath.TryThroughPoints((0, 0), (10, 0.001), (20, 0), out _, out ArcFailure failure).Should().BeFalse();

        failure.Should().Be(ArcFailure.Collinear);
    }

    [Fact]
    public void A_middle_point_on_an_end_or_two_equal_ends_are_coincident_points()
    {
        ArcMath.TryThroughPoints((0, 0), (0, 0), (10, 0), out _, out ArcFailure onStart).Should().BeFalse();
        ArcMath.TryThroughPoints((0, 0), (10, 0), (10, 0), out _, out ArcFailure onEnd).Should().BeFalse();
        ArcMath.TryThroughPoints((0, 0), (5, 5), (0, 0), out _, out ArcFailure sameEnds).Should().BeFalse();

        onStart.Should().Be(ArcFailure.CoincidentPoints);
        onEnd.Should().Be(ArcFailure.CoincidentPoints);
        sameEnds.Should().Be(ArcFailure.CoincidentPoints);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void The_tangents_of_an_arc_follow_the_direction_of_travel(int side)
    {
        // A half circle drawn on one side or the other: it leaves along the first tangent and arrives along the opposite one.
        ArcMath.TryThroughPoints((0, 0), (5, 5 * side), (10, 0), out Arc2D arc, out _).Should().BeTrue();

        (double sx, double sy) = arc.StartTangent;
        (double ex, double ey) = arc.EndTangent;

        sx.Should().BeApproximately(0, 1e-9);
        sy.Should().BeApproximately(side, 1e-9);
        ex.Should().BeApproximately(0, 1e-9);
        ey.Should().BeApproximately(-side, 1e-9);
        ArcMath.DeflectionDegrees(arc.StartTangent, arc.EndTangent).Should().BeApproximately(180, 1e-9);
    }

    [Fact]
    public void The_low_wall_is_tangent_to_both_straight_walls_and_a_kinked_one_is_not()
    {
        ArcMath.TryThroughPoints((30, 16), (30 + (4 * Math.Cos(-Math.PI / 4)), 20 - (4 * Math.Cos(-Math.PI / 4))), (34, 20), out Arc2D arc, out _).Should().BeTrue();

        // Straight A runs along +x into the arc, straight B runs along +y out of it.
        ArcMath.AreTangent((1, 0), arc.StartTangent).Should().BeTrue();
        ArcMath.AreTangent(arc.EndTangent, (0, 1)).Should().BeTrue();
        ArcMath.AreTangent((1, 1), arc.StartTangent).Should().BeFalse();
        ArcMath.DeflectionDegrees((1, 1), arc.StartTangent).Should().BeApproximately(45, 1e-9);
    }

    [Fact]
    public void Tangency_stops_at_a_tenth_of_a_degree()
    {
        double inside = 0.09 * Math.PI / 180.0;
        double outside = 0.11 * Math.PI / 180.0;

        ArcMath.AreTangent((1, 0), (Math.Cos(inside), Math.Sin(inside))).Should().BeTrue();
        ArcMath.AreTangent((1, 0), (Math.Cos(outside), Math.Sin(outside))).Should().BeFalse();
        ArcMath.AreTangent((1, 0), (Math.Cos(-outside), Math.Sin(-outside))).Should().BeFalse("the angle has no sign");
    }

    [Fact]
    public void Opposite_directions_are_a_deflection_of_180_degrees_and_a_null_vector_is_aligned()
    {
        ArcMath.DeflectionDegrees((1, 0), (-1, 0)).Should().BeApproximately(180, 1e-9);
        ArcMath.DeflectionDegrees((0, 0), (1, 0)).Should().Be(0);
    }

    [Theory]
    [InlineData(190, -170)]
    [InlineData(-190, 170)]
    [InlineData(180, 180)]
    [InlineData(-180, 180)]
    [InlineData(720, 0)]
    public void Angles_are_normalized_to_minus_180_exclusive_to_180_inclusive(double degrees, double expected) =>
        ArcMath.NormalizeDegrees(degrees).Should().BeApproximately(expected, 1e-9);
}
