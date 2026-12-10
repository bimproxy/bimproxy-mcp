// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Geometry.References;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Pure computation of the point references.</summary>
public sealed class PlanGeometryTests
{
    [Fact]
    public void Perpendicular_lines_cross_exactly()
    {
        LineIntersection hit = PlanGeometry.IntersectLines(new PlanLine(0, 3, 10, 3), new PlanLine(4, -2, 4, 8))!.Value;

        (hit.Point.X, hit.Point.Y).Should().Be((4.0, 3.0));
        (hit.T, hit.U).Should().Be((0.4, 0.5));
    }

    [Fact]
    public void Oblique_lines_cross_without_rounding()
    {
        double angle = 17.3 * Math.PI / 180;
        var a = new PlanLine(0, 0, 20 * Math.Cos(angle), 20 * Math.Sin(angle));
        var b = new PlanLine(7.123456789, -5, 7.123456789 + (6 * Math.Cos(angle + (Math.PI / 2))), -5 + (6 * Math.Sin(angle + (Math.PI / 2))));

        LineIntersection hit = PlanGeometry.IntersectLines(a, b)!.Value;

        // The point is on both lines to machine precision, far below a millimetre.
        Distance(hit.Point, a).Should().BeLessThan(1e-12);
        Distance(hit.Point, b).Should().BeLessThan(1e-12);
        hit.Point.X.Should().NotBe(Math.Round(hit.Point.X, 3), "the intersection is not rounded to the millimetre");
    }

    [Fact]
    public void Parallel_and_empty_lines_have_no_intersection()
    {
        PlanGeometry.IntersectLines(new PlanLine(0, 0, 10, 0), new PlanLine(0, 2, 10, 2)).Should().BeNull();
        PlanGeometry.IntersectLines(new PlanLine(0, 0, 10, 0), new PlanLine(-5, 0, 20, 0)).Should().BeNull();
        PlanGeometry.IntersectLines(new PlanLine(1, 1, 1, 1), new PlanLine(0, 0, 5, 5)).Should().BeNull();
    }

    [Fact]
    public void Segments_cross_only_inside_both_ends()
    {
        PlanGeometry.IntersectSegments(new PlanLine(0, 0, 10, 0), new PlanLine(5, -1, 5, 1)).Should().Be(new PlanXY(5, 0));
        PlanGeometry.IntersectSegments(new PlanLine(0, 0, 10, 0), new PlanLine(5, 1, 5, 4)).Should().BeNull("the lines cross but the second segment stops short");
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(0.5, 6)]
    [InlineData(1, 10)]
    public void A_normalized_position_is_on_the_segment(double at, double x)
    {
        PlanXY point = PlanGeometry.PointAt(new PlanLine(2, 0, 10, 0), at);

        (point.X, point.Y).Should().Be((x, 0.0));
    }

    [Fact]
    public void A_distance_is_measured_from_either_end_and_never_beyond()
    {
        var line = new PlanLine(0, 0, 0, 8);

        PlanGeometry.PointAtDistance(line, fromEnd: false, 2).Should().Be(new PlanXY(0, 2));
        PlanGeometry.PointAtDistance(line, fromEnd: true, 2).Should().Be(new PlanXY(0, 6));
        PlanGeometry.PointAtDistance(line, fromEnd: false, 8).Should().Be(new PlanXY(0, 8));
        PlanGeometry.PointAtDistance(line, fromEnd: false, 8.001).Should().BeNull();
        PlanGeometry.PointAtDistance(line, fromEnd: true, 9).Should().BeNull();
        PlanGeometry.PointAtDistance(line, fromEnd: false, -1).Should().BeNull();
        PlanGeometry.PointAtDistance(new PlanLine(1, 1, 1, 1), fromEnd: false, 0).Should().BeNull();
    }

    [Fact]
    public void The_nearest_candidate_within_the_radius_is_found()
    {
        PlanXY[] candidates = [new(0, 0), new(10, 0)];

        PlanGeometry.Nearest(0.12, 0, candidates, 0.3, 0.001, out PlanXY found).Should().Be(NearestOutcome.Found);
        found.Should().Be(new PlanXY(0, 0));
    }

    [Fact]
    public void Nothing_is_found_beyond_the_radius_or_without_candidates()
    {
        PlanGeometry.Nearest(0.5, 0, [new PlanXY(0, 0)], 0.3, 0.001, out _).Should().Be(NearestOutcome.None);
        PlanGeometry.Nearest(0, 0, [], 0.3, 0.001, out _).Should().Be(NearestOutcome.None);
    }

    [Fact]
    public void Two_distinct_candidates_at_the_same_distance_are_a_tie()
    {
        PlanGeometry.Nearest(0, 0, [new PlanXY(0.1, 0), new PlanXY(-0.1, 0)], 0.3, 0.001, out _).Should().Be(NearestOutcome.Tie);
        PlanGeometry.Nearest(0, 0, [new PlanXY(0.1, 0), new PlanXY(0, -0.1005)], 0.3, 0.001, out _).Should().Be(NearestOutcome.Tie);
        PlanGeometry.Nearest(0, 0, [new PlanXY(0.1, 0), new PlanXY(0, -0.12)], 0.3, 0.001, out PlanXY found).Should().Be(NearestOutcome.Found);
        found.Should().Be(new PlanXY(0.1, 0));
    }

    [Fact]
    public void A_wall_end_on_a_grid_crossing_is_one_candidate_not_a_tie()
    {
        PlanGeometry.Nearest(0.05, 0, [new PlanXY(0, 0), new PlanXY(0, 1e-9)], 0.3, 0.001, out PlanXY found).Should().Be(NearestOutcome.Found);
        found.X.Should().Be(0);
    }

    private static double Distance(PlanXY p, PlanLine line)
    {
        double dx = line.X2 - line.X1;
        double dy = line.Y2 - line.Y1;
        return Math.Abs(((p.X - line.X1) * dy) - ((p.Y - line.Y1) * dx)) / Math.Sqrt((dx * dx) + (dy * dy));
    }
}
