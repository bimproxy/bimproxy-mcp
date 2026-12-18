// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Styles;

namespace BIMproxy.Core.Tests.Styles;

/// <summary>Tests of <see cref="FillPatternRules"/>: a pattern is checked before Revit sees it.</summary>
public sealed class FillPatternRulesTests
{
    [Theory]
    [InlineData("Diagonal 3 mm")]
    [InlineData("  trimmed  ")]
    public void A_plain_name_is_accepted_and_trimmed(string name)
    {
        FillPatternRules.ValidateName(name, "name").Should().Be(name.Trim());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a:b")]
    [InlineData("a{b}")]
    [InlineData("a|b")]
    public void A_name_that_is_empty_or_holds_a_forbidden_character_is_refused(string? name)
    {
        Action act = () => FillPatternRules.ValidateName(name, "name");

        act.Should().Throw<BimproxyException>();
    }

    [Fact]
    public void A_name_of_more_than_100_characters_is_refused()
    {
        Action act = () => FillPatternRules.ValidateName(new string('a', 101), "name");

        act.Should().Throw<BimproxyException>();
        FillPatternRules.ValidateName(new string('a', 100), "name").Should().HaveLength(100);
    }

    [Fact]
    public void A_hatch_is_one_grid_at_the_angle_and_spacing()
    {
        IReadOnlyList<FillGridSpec> grids = FillPatternRules.FromHatch(45, 0.003, null);

        grids.Should().ContainSingle();
        grids[0].Angle.Should().Be(45);
        grids[0].Offset.Should().Be(0.003);
        FillPatternRules.Kind(grids).Should().Be("parallel");
    }

    [Fact]
    public void A_crosshatch_adds_a_second_grid_at_a_right_angle()
    {
        IReadOnlyList<FillGridSpec> grids = FillPatternRules.FromHatch(30, 0.2, 0.1);

        grids.Should().HaveCount(2);
        grids[1].Angle.Should().Be(120);
        grids[1].Offset.Should().Be(0.1);
        FillPatternRules.Kind(grids).Should().Be("crosshatch");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_spacing_must_be_above_zero(double spacing)
    {
        Action act = () => FillPatternRules.FromHatch(45, spacing, null);

        act.Should().Throw<BimproxyException>();
    }

    [Fact]
    public void An_angle_must_be_finite()
    {
        Action act = () => FillPatternRules.FromHatch(double.NaN, 0.003, null);

        act.Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Custom_grids_with_dashes_are_accepted_and_called_custom()
    {
        var grids = new List<FillGridSpec>
        {
            new() { Angle = 0, Offset = 0.01, Segments = [0.006, 0.002] },
            new() { Angle = 90, Offset = 0.01, Origin = [0.001, 0.002], Shift = 0.003 },
        };

        FillPatternRules.ValidateGrids(grids).Should().HaveCount(2);
        FillPatternRules.Kind(grids).Should().Be("custom");
    }

    [Fact]
    public void Between_one_and_fifty_grids_are_accepted()
    {
        FillPatternRules.ValidateGrids([new FillGridSpec { Angle = 0, Offset = 0.01 }]).Should().ContainSingle();

        Action none = () => FillPatternRules.ValidateGrids([]);
        Action tooMany = () => FillPatternRules.ValidateGrids([.. System.Linq.Enumerable.Repeat(new FillGridSpec { Angle = 0, Offset = 0.01 }, 51)]);

        none.Should().Throw<BimproxyException>();
        tooMany.Should().Throw<BimproxyException>();
    }

    [Fact]
    public void A_grid_with_a_zero_offset_is_refused()
    {
        Action act = () => FillPatternRules.ValidateGrids([new FillGridSpec { Angle = 0, Offset = 0 }]);

        act.Should().Throw<BimproxyException>();
    }

    [Theory]
    [MemberData(nameof(BadSegments))]
    public void Segments_must_come_in_pairs_with_no_negative_length_and_one_positive(double[] segments)
    {
        Action act = () => FillPatternRules.ValidateGrids([new FillGridSpec { Angle = 0, Offset = 0.01, Segments = segments }]);

        act.Should().Throw<BimproxyException>();
    }

    public static IEnumerable<object[]> BadSegments()
    {
        yield return new object[] { new[] { 0.005 } };
        yield return new object[] { new[] { 0.005, 0.002, 0.001 } };
        yield return new object[] { new[] { 0.005, -0.002 } };
        yield return new object[] { new[] { 0.0, 0.0 } };
        yield return new object[] { Array.Empty<double>() };
    }

    [Fact]
    public void An_origin_must_be_two_finite_numbers()
    {
        Action wrongLength = () => FillPatternRules.ValidateGrids([new FillGridSpec { Angle = 0, Offset = 0.01, Origin = [0.0] }]);
        Action notFinite = () => FillPatternRules.ValidateGrids([new FillGridSpec { Angle = 0, Offset = 0.01, Origin = [0.0, double.NaN] }]);

        wrongLength.Should().Throw<BimproxyException>();
        notFinite.Should().Throw<BimproxyException>();
    }
}
