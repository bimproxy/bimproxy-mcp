// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class CurtainGridMathTests
{
    [Theory]
    [InlineData("fixed_distance", 0.15, CurtainLayoutKind.FixedDistance, 0.15)]
    [InlineData("maximum_spacing", 1.2, CurtainLayoutKind.MaximumSpacing, 1.2)]
    [InlineData("fixed_number", 6.0, CurtainLayoutKind.FixedNumber, 6.0)]
    public void A_layout_with_a_valid_value_is_parsed(string layout, double value, CurtainLayoutKind kind, double expected)
    {
        bool ok = CurtainGridMath.TryParseLayout(layout, value, out CurtainLayoutSpec spec, out string? error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        spec.Should().Be(new CurtainLayoutSpec(kind, expected));
    }

    [Fact]
    public void None_takes_no_value_and_the_others_need_one()
    {
        CurtainGridMath.TryParseLayout("none", null, out CurtainLayoutSpec none, out _).Should().BeTrue();
        none.Should().Be(CurtainLayoutSpec.NoLines);

        CurtainGridMath.TryParseLayout("none", 1.0, out _, out string? withValue).Should().BeFalse();
        withValue.Should().Contain("none");
        CurtainGridMath.TryParseLayout("fixed_distance", null, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("fixed_distance", 0.0)]
    [InlineData("fixed_distance", -1.0)]
    [InlineData("fixed_distance", 100.5)]
    [InlineData("maximum_spacing", double.NaN)]
    [InlineData("fixed_number", 0.0)]
    [InlineData("fixed_number", 2.5)]
    [InlineData("fixed_number", 501.0)]
    public void A_value_out_of_range_is_refused_with_the_bounds(string layout, double value)
    {
        CurtainGridMath.TryParseLayout(layout, value, out _, out string? error).Should().BeFalse();

        error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void An_unknown_layout_is_refused_and_minimum_spacing_is_read_only()
    {
        CurtainGridMath.TryParseLayout("minimum_spacing", 1.0, out _, out _).Should().BeFalse();
        CurtainGridMath.TryParseLayout("diagonal", 1.0, out _, out _).Should().BeFalse();
        CurtainGridMath.TryParseLayout(null, null, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Layout_names_follow_the_values_revit_stores_and_the_contract()
    {
        CurtainGridMath.LayoutName((CurtainLayoutKind)0).Should().Be(CurtainLayouts.None);
        CurtainGridMath.LayoutName((CurtainLayoutKind)1).Should().Be(CurtainLayouts.FixedDistance);
        CurtainGridMath.LayoutName((CurtainLayoutKind)2).Should().Be(CurtainLayouts.FixedNumber);
        CurtainGridMath.LayoutName((CurtainLayoutKind)3).Should().Be(CurtainLayouts.MaximumSpacing);
        CurtainGridMath.LayoutName((CurtainLayoutKind)4).Should().Be(CurtainLayouts.MinimumSpacing);
        CurtainGridMath.LayoutName((CurtainLayoutKind)9).Should().Be(CurtainLayouts.Other);
    }

    [Fact]
    public void Two_layouts_are_the_same_within_a_tenth_of_a_millimetre_or_by_count()
    {
        new CurtainLayoutSpec(CurtainLayoutKind.FixedDistance, 0.15).SameAs(new CurtainLayoutSpec(CurtainLayoutKind.FixedDistance, 0.15004)).Should().BeTrue();
        new CurtainLayoutSpec(CurtainLayoutKind.FixedDistance, 0.15).SameAs(new CurtainLayoutSpec(CurtainLayoutKind.FixedDistance, 0.151)).Should().BeFalse();
        new CurtainLayoutSpec(CurtainLayoutKind.FixedDistance, 0.15).SameAs(new CurtainLayoutSpec(CurtainLayoutKind.MaximumSpacing, 0.15)).Should().BeFalse();
        new CurtainLayoutSpec(CurtainLayoutKind.FixedNumber, 6).SameAs(new CurtainLayoutSpec(CurtainLayoutKind.FixedNumber, 7)).Should().BeFalse();
        CurtainLayoutSpec.NoLines.SameAs(new CurtainLayoutSpec(CurtainLayoutKind.None, 3)).Should().BeTrue();
    }

    [Fact]
    public void Positions_inside_the_wall_and_away_from_lines_are_accepted()
    {
        CurtainGridMath.FirstPositionIssue([1.0, 2.0], [0.5, 1.5, 3.0], 6.0).Should().BeNull();
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(6.0)]
    [InlineData(6.5)]
    [InlineData(double.NaN)]
    public void A_position_at_an_end_or_outside_the_wall_is_out_of_range(double position)
    {
        CurtainPositionIssue? issue = CurtainGridMath.FirstPositionIssue([], [3.0, position], 6.0);

        issue.Should().Be(new CurtainPositionIssue(1, CurtainPositionProblem.OutOfRange));
    }

    [Fact]
    public void A_position_on_an_existing_line_or_given_twice_is_refused_with_its_index()
    {
        CurtainGridMath.FirstPositionIssue([2.0], [1.0, 2.0005], 6.0)
            .Should().Be(new CurtainPositionIssue(1, CurtainPositionProblem.OnExistingLine));
        CurtainGridMath.FirstPositionIssue([2.0], [1.0, 3.0, 1.0004], 6.0)
            .Should().Be(new CurtainPositionIssue(2, CurtainPositionProblem.Duplicate));
    }

    [Fact]
    public void A_spacing_gives_exact_positions_from_the_start_and_none_at_the_far_end()
    {
        IReadOnlyList<double>? positions = CurtainGridMath.SpacedPositions(0.2, 16.0);

        positions.Should().NotBeNull().And.HaveCount(79);
        positions![0].Should().Be(0.2);
        positions[2].Should().Be(0.6);
        positions[78].Should().Be(15.8);
        CurtainGridMath.FirstPositionIssue([], positions, 16.0).Should().BeNull();
        CurtainGridMath.SpacedPositions(1.5, 4.0).Should().Equal(1.5, 3.0);
    }

    [Theory]
    [InlineData(0.005, 4.0)]
    [InlineData(101.0, 400.0)]
    [InlineData(double.NaN, 4.0)]
    [InlineData(0.01, 6.0)]
    public void A_spacing_out_of_range_or_over_500_lines_gives_null(double spacing, double extent)
    {
        CurtainGridMath.SpacedPositions(spacing, extent).Should().BeNull();
    }

    [Fact]
    public void A_spacing_as_long_as_the_wall_gives_no_line()
    {
        CurtainGridMath.SpacedPositions(6.0, 6.0).Should().BeEmpty();
        CurtainGridMath.SpacedPositions(0.01, 5.0).Should().HaveCount(499);
    }

    [Fact]
    public void A_cell_index_counts_the_lines_before_the_centre()
    {
        double[] lines = [1.0, 2.0, 3.0];

        CurtainGridMath.CellIndex(lines, 0.5).Should().Be(0);
        CurtainGridMath.CellIndex(lines, 1.5).Should().Be(1);
        CurtainGridMath.CellIndex(lines, 9.0).Should().Be(3);
        CurtainGridMath.CellIndex([], 1.0).Should().Be(0);
    }

    [Theory]
    [InlineData("SC Curtain Wall", "SC Curtain Wall")]
    [InlineData("SC Curtain Wall (BIMproxy grid V150 M12)", "SC Curtain Wall")]
    [InlineData("SC Curtain Wall (BIMproxy layout V fd150 H none) (BIMproxy layout V none H none)", "SC Curtain Wall")]
    [InlineData("Wall (custom)", "Wall (custom)")]
    public void The_suffix_of_a_copy_made_by_the_tool_is_dropped_from_the_root_name(string name, string root)
    {
        CurtainGridMath.RootTypeName(name).Should().Be(root);
    }

    [Fact]
    public void The_copy_name_carries_both_layouts_and_never_grows_on_a_second_change()
    {
        var vertical = new CurtainLayoutSpec(CurtainLayoutKind.FixedDistance, 0.15);
        var horizontal = new CurtainLayoutSpec(CurtainLayoutKind.FixedNumber, 4);

        string first = CurtainGridMath.LayoutTypeName("SC Curtain Wall", vertical, horizontal);
        string second = CurtainGridMath.LayoutTypeName(first, CurtainLayoutSpec.NoLines, new CurtainLayoutSpec(CurtainLayoutKind.MaximumSpacing, 2.1));

        first.Should().Be("SC Curtain Wall (BIMproxy layout V fd150 H fn4)");
        second.Should().Be("SC Curtain Wall (BIMproxy layout V none H ms2100)");
    }
}
