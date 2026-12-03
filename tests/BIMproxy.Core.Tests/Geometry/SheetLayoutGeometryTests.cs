// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class SheetLayoutGeometryTests
{
    private static readonly SheetRect Frame = new(0, 0, 0.8, 0.5);

    [Fact]
    public void Rectangles_that_share_area_overlap_but_touching_edges_do_not()
    {
        SheetLayoutGeometry.Overlap(new SheetRect(0, 0, 0.4, 0.4), new SheetRect(0.3, 0.3, 0.7, 0.5)).Should().BeTrue();
        SheetLayoutGeometry.Overlap(new SheetRect(0, 0, 0.4, 0.4), new SheetRect(0.4, 0, 0.8, 0.4)).Should().BeFalse();
        SheetLayoutGeometry.Overlap(new SheetRect(0, 0, 0.2, 0.2), new SheetRect(0.5, 0.3, 0.7, 0.5)).Should().BeFalse();
    }

    [Fact]
    public void Overlaps_are_listed_as_index_pairs()
    {
        SheetRect[] boxes = [new(0, 0, 0.4, 0.4), new(0.3, 0.3, 0.6, 0.5), new(0.7, 0, 0.8, 0.1)];

        SheetLayoutGeometry.FindOverlaps(boxes).Should().Equal([(0, 1)]);
    }

    [Fact]
    public void Rectangles_leaving_the_frame_are_found()
    {
        SheetRect[] boxes = [new(0.1, 0.1, 0.5, 0.4), new(0.5, 0.1, 0.9, 0.4), new(-0.1, 0, 0.1, 0.2)];

        SheetLayoutGeometry.FindOutside(Frame, boxes).Should().Equal(1, 2);
    }

    [Fact]
    public void Centre_alignment_moves_the_centre_onto_the_reference_centre()
    {
        var reference = new SheetRect(0.1, 0.1, 0.5, 0.3);
        var moving = new SheetRect(0.4, 0.2, 0.6, 0.6);

        (double dx, double dy) = SheetLayoutGeometry.AlignOffset(reference, moving, ViewportAnchors.Center);

        dx.Should().BeApproximately(-0.2, 1e-9);
        dy.Should().BeApproximately(-0.2, 1e-9);
    }

    [Fact]
    public void Bottom_left_alignment_moves_the_corner_onto_the_reference_corner()
    {
        var reference = new SheetRect(0.1, 0.1, 0.5, 0.3);
        var moving = new SheetRect(0.4, 0.2, 0.6, 0.6);

        (double dx, double dy) = SheetLayoutGeometry.AlignOffset(reference, moving, ViewportAnchors.BottomLeft);

        dx.Should().BeApproximately(-0.3, 1e-9);
        dy.Should().BeApproximately(-0.1, 1e-9);
    }

    [Fact]
    public void An_unknown_anchor_is_refused()
    {
        Action act = () => SheetLayoutGeometry.AlignOffset(Frame, Frame, "middle");

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
