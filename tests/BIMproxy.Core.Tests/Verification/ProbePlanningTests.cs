// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Revit.Verification;

namespace BIMproxy.Core.Tests.Verification;

// Pure planning of the probes (src/BIMproxy.Revit/Verification/ProbePlanning.cs, compiled into this project).
public sealed class ProbePlanningTests
{
    [Fact]
    public void The_sample_merges_created_and_modified_distinct_in_id_order()
    {
        TouchedSample sample = TouchedSample.Create([30, 10, 20], [20, 5], 10);

        sample.Ids.Should().Equal(5, 10, 20, 30);
        sample.Total.Should().Be(4);
        sample.IsSampled.Should().BeFalse();
    }

    [Fact]
    public void Above_the_sample_size_the_first_ids_in_id_order_are_kept_with_the_total()
    {
        TouchedSample sample = TouchedSample.Create([9, 3, 7, 1], [5, 2], 3);

        sample.Ids.Should().Equal(1, 2, 3);
        sample.Total.Should().Be(6);
        sample.IsSampled.Should().BeTrue();
    }

    [Fact]
    public void A_sample_exactly_at_the_size_is_not_sampled()
    {
        TouchedSample sample = TouchedSample.Create([1, 2], [3], 3);

        sample.IsSampled.Should().BeFalse();
        sample.Ids.Should().HaveCount(3);
    }

    [Fact]
    public void Invalid_ids_are_ignored_and_an_empty_write_has_nothing_to_read()
    {
        TouchedSample.Create([0, -1], [], 5).Total.Should().Be(0);
        TouchedSample.Create([], [], 5).Ids.Should().BeEmpty();
    }

    [Fact]
    public void A_sample_size_below_one_is_refused()
    {
        Action act = () => TouchedSample.Create([1], [], 0);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void The_box_is_enlarged_in_plan_only()
    {
        var box = new ProbeBox(0, 1, 2, 3, 4, 5);

        box.EnlargedInPlan(1).Should().Be(new ProbeBox(-1, 0, 2, 4, 5, 5));
    }

    [Fact]
    public void A_negative_or_invalid_margin_leaves_the_box_unchanged()
    {
        var box = new ProbeBox(0, 1, 2, 3, 4, 5);

        box.EnlargedInPlan(-2).Should().Be(box);
        box.EnlargedInPlan(double.NaN).Should().Be(box);
    }

    [Fact]
    public void An_inverted_or_infinite_box_is_not_valid()
    {
        new ProbeBox(0, 0, 0, 1, 1, 1).IsValid.Should().BeTrue();
        new ProbeBox(2, 0, 0, 1, 1, 1).IsValid.Should().BeFalse();
        new ProbeBox(0, 0, 0, double.PositiveInfinity, 1, 1).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Boxes_that_overlap_or_touch_intersect_and_separate_ones_do_not()
    {
        var box = new ProbeBox(0, 0, 0, 2, 2, 3);

        box.Intersects(new ProbeBox(1, 1, 1, 4, 4, 4)).Should().BeTrue();
        box.Intersects(new ProbeBox(2, 0, 0, 3, 1, 1)).Should().BeTrue("touching boxes meet, as in Revit's filter");
        box.Intersects(new ProbeBox(2.01, 0, 0, 3, 1, 1)).Should().BeFalse();
        box.Intersects(new ProbeBox(0, 0, 3.5, 1, 1, 6)).Should().BeFalse("a box on another level does not meet");
    }

    [Fact]
    public void The_union_holds_every_box_and_is_null_without_boxes()
    {
        ProbeBox.Union([new ProbeBox(0, 0, 0, 1, 1, 1), new ProbeBox(-2, 3, 0.5, 0, 5, 4)])
            .Should().Be(new ProbeBox(-2, 0, 0, 1, 5, 4));
        ProbeBox.Union([]).Should().BeNull();
    }

    [Fact]
    public void The_deadline_is_passed_once_the_budget_is_spent()
    {
        TimeSpan now = TimeSpan.Zero;
        var deadline = new ProbeDeadline(TimeSpan.FromMilliseconds(300), () => now);

        deadline.IsPassed.Should().BeFalse();
        now = TimeSpan.FromMilliseconds(299);
        deadline.IsPassed.Should().BeFalse();
        now = TimeSpan.FromMilliseconds(300);
        deadline.IsPassed.Should().BeTrue();
    }

    [Fact]
    public void The_default_deadline_uses_the_product_budget()
    {
        ProbeDeadline.StartDefault().Budget.Should().Be(TimeSpan.FromMilliseconds(ProbeLimits.TimeBudgetMilliseconds));
    }
}
