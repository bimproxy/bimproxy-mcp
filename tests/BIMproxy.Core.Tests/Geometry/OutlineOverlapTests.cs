// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Area shared by two outlines: disjoint, touching, overlapping, nested, concave and curved.</summary>
public sealed class OutlineOverlapTests
{
    private const double Tolerance = 1e-6;

    [Fact]
    public void Disjoint_outlines_share_nothing()
    {
        OutlineOverlap.AreaSquareMetres(Rect(0, 0, 4, 4), Rect(10, 0, 14, 4)).Should().Be(0);
        OutlineOverlap.Overlaps(Rect(0, 0, 4, 4), Rect(0, 6, 4, 8)).Should().BeFalse();
    }

    [Fact]
    public void Outlines_touching_along_an_edge_or_at_a_corner_do_not_overlap()
    {
        OutlineOverlap.AreaSquareMetres(Rect(0, 0, 4, 4), Rect(4, 0, 8, 4)).Should().BeApproximately(0, Tolerance);
        OutlineOverlap.AreaSquareMetres(Rect(0, 0, 4, 4), Rect(4, 4, 8, 8)).Should().BeApproximately(0, Tolerance);
        OutlineOverlap.Overlaps(Rect(0, 0, 4, 4), Rect(4, 1, 8, 3)).Should().BeFalse("a shared edge shorter than the first side is still an edge");
    }

    [Fact]
    public void Overlapping_outlines_share_the_area_of_the_intersection()
    {
        OutlineOverlap.AreaSquareMetres(Rect(0, 0, 4, 4), Rect(3, 1, 8, 6)).Should().BeApproximately(3, Tolerance);
        OutlineOverlap.Overlaps(Rect(0, 0, 4, 4), Rect(3, 1, 8, 6)).Should().BeTrue();
    }

    [Fact]
    public void An_outline_inside_another_shares_its_whole_area_in_either_order()
    {
        List<Point2D> inner = Rect(2, 2, 4, 5);
        OutlineOverlap.AreaSquareMetres(Rect(0, 0, 10, 10), inner).Should().BeApproximately(6, Tolerance);
        OutlineOverlap.AreaSquareMetres(inner, Rect(0, 0, 10, 10)).Should().BeApproximately(6, Tolerance);
    }

    [Fact]
    public void The_direction_of_the_loops_does_not_matter()
    {
        List<Point2D> clockwise = Rect(3, 1, 8, 6);
        clockwise.Reverse();

        OutlineOverlap.AreaSquareMetres(Rect(0, 0, 4, 4), clockwise).Should().BeApproximately(3, Tolerance);
    }

    [Fact]
    public void A_concave_outline_is_clipped_where_it_is_not_there()
    {
        // An L: the square 0..6 without its corner 3..6 x 3..6.
        List<Point2D> l = [new(0, 0), new(6, 0), new(6, 3), new(3, 3), new(3, 6), new(0, 6)];

        OutlineOverlap.AreaSquareMetres(l, Rect(2, 2, 5, 5)).Should().BeApproximately(1 + 2 + 2, Tolerance, "the square meets the L on 1 + 2 + 2 m2, not on the missing corner");
        OutlineOverlap.AreaSquareMetres(l, Rect(4, 4, 6, 6)).Should().BeApproximately(0, Tolerance, "it lies in the notch");
    }

    [Fact]
    public void A_surface_with_a_hole_is_not_shared_where_the_hole_is()
    {
        List<Point2D> hole = Rect(4, 4, 6, 6);

        double onSurface = OutlineOverlap.AreaOnSurface(Rect(3, 3, 7, 7), Rect(0, 0, 10, 10), [hole]);

        onSurface.Should().BeApproximately(16 - 4, Tolerance);
        OutlineOverlap.AreaOnSurface(Rect(4.5, 4.5, 5.5, 5.5), Rect(0, 0, 10, 10), [hole]).Should().Be(0);
    }

    [Fact]
    public void Two_discs_share_the_lens_between_them()
    {
        // Two circles of radius 5 whose centres are 6 apart: lens area = 2 r2 acos(d / 2r) - (d / 2) sqrt(4 r2 - d2).
        double expected = (2 * 25 * Math.Acos(6 / 10.0)) - (3 * Math.Sqrt(100 - 36));

        double shared = OutlineOverlap.AreaSquareMetres(Disc(0, 0, 5), Disc(6, 0, 5));

        shared.Should().BeApproximately(expected, 0.02);
    }

    [Fact]
    public void Two_outlines_that_share_an_arc_from_either_side_touch_without_overlapping()
    {
        // A quarter disc of radius 3 and the corner of the square 3 x 3 that lies outside it: the arc is their common edge.
        double middle = 3 * Math.Sqrt(0.5);
        IReadOnlyList<OutlineEdge> disc = OutlineValidator.ValidateLoop([[0, 0], [3, 0], [0, 3]], [Through(2, middle, middle)], 0.0008);
        IReadOnlyList<OutlineEdge> corner = OutlineValidator.ValidateLoop([[3, 0], [3, 3], [0, 3]], [Through(3, middle, middle)], 0.0008);

        OutlineOverlap.AreaSquareMetres(OutlineValidator.ToPolygon(disc), OutlineValidator.ToPolygon(corner)).Should().BeLessThan(OutlineOverlap.ToleranceSquareMetres);
        OutlineOverlap.AreaSquareMetres(OutlineValidator.ToPolygon(disc), Rect(0, 0, 3, 3)).Should().BeApproximately(9 * Math.PI / 4, 0.02, "the quarter disc lies inside the square");
    }
    [Fact]
    public void Outlines_with_fewer_than_three_points_share_nothing_and_null_is_refused()
    {
        OutlineOverlap.AreaSquareMetres([new Point2D(0, 0), new Point2D(1, 1)], Rect(0, 0, 4, 4)).Should().Be(0);
        Action act = () => OutlineOverlap.AreaSquareMetres(null!, Rect(0, 0, 4, 4));
        act.Should().Throw<ArgumentNullException>();
    }

    private static List<Point2D> Rect(double x0, double y0, double x1, double y1) => [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)];

    private static List<Point2D> Disc(double cx, double cy, double radius)
    {
        IReadOnlyList<OutlineEdge> edges = OutlineValidator.ValidateLoop([[cx - radius, cy], [cx + radius, cy]], [Through(1, cx, cy - radius), Through(2, cx, cy + radius)], 0.0008);
        return [.. OutlineValidator.ToPolygon(edges)];
    }

    private static WallArcInput Through(int segment, double x, double y) => new() { Segment = segment, Through = new PlanPoint(x, y) };
}
