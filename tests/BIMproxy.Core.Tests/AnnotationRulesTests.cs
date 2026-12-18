// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests;

/// <summary>Tests of <see cref="AnnotationRules"/>: arguments of the annotation tools are checked before Revit sees them.</summary>
public sealed class AnnotationRulesTests
{
    private const double Tolerance = 0.0008;

    [Theory]
    [InlineData("OST_Doors", "OST_DoorTags", true)]
    [InlineData("OST_Windows", "OST_WindowTags", true)]
    [InlineData("OST_Walls", "OST_WallTags", true)]
    [InlineData("OST_StructuralFraming", "OST_StructuralFramingTags", true)]
    [InlineData("OST_Doors", "OST_KeynoteTags", true)]
    [InlineData("OST_Walls", "OST_MultiCategoryTags", true)]
    [InlineData("OST_Walls", "OST_MaterialTags", true)]
    [InlineData("OST_Rooms", "OST_MaterialTags", false)]
    [InlineData("OST_Rooms", "OST_RoomTags", true)]
    [InlineData("OST_Areas", "OST_AreaTags", true)]
    [InlineData("OST_Doors", "OST_WindowTags", false)]
    [InlineData("OST_Rooms", "OST_KeynoteTags", false)]
    [InlineData("OST_Areas", "OST_RoomTags", false)]
    [InlineData("OST_Doors", "", false)]
    public void A_tag_type_must_suit_the_category_it_tags(string element, string tag, bool expected)
    {
        AnnotationRules.IsTagCategoryFor(element, tag).Should().Be(expected);
    }

    [Fact]
    public void An_open_polyline_needs_two_points_and_keeps_all_of_them()
    {
        IReadOnlyList<Point2D> points = AnnotationRules.ValidatePolyline(Points([0, 0], [5, 0], [5, 3]), closed: false, Tolerance);

        points.Should().HaveCount(3);
    }

    [Fact]
    public void A_closed_polyline_is_validated_as_an_outline()
    {
        IReadOnlyList<Point2D> points = AnnotationRules.ValidatePolyline(Points([0, 0], [4, 0], [4, 3], [0, 0]), closed: true, Tolerance);

        points.Should().HaveCount(3);
    }

    [Theory]
    [MemberData(nameof(InvalidPolylines))]
    public void Invalid_polylines_are_refused_with_a_clear_message(IReadOnlyList<IReadOnlyList<double>>? points, bool closed, string expected)
    {
        BimproxyException error = FluentActions.Invoking(() => AnnotationRules.ValidatePolyline(points, closed, Tolerance)).Should().Throw<BimproxyException>().Which;

        error.Code.Should().Be("invalid_arguments");
        error.Message.Should().Contain(expected);
    }

    public static TheoryData<IReadOnlyList<IReadOnlyList<double>>?, bool, string> InvalidPolylines() => new()
    {
        { null, false, "at least 2 points" },
        { Points([0, 0]), false, "at least 2 points" },
        { Points([0, 0], [0, 0]), false, "too close" },
        { Points([0, 0], [double.NaN, 1]), false, "two finite numbers" },
        { Points([0, 0], [5, 0]), true, "at least 3 points" },
        { Points([0, 0], [4, 4], [4, 0], [0, 4]), true, "crosses itself" },
    };

    [Fact]
    public void A_counter_clockwise_outline_is_reversed_so_that_it_runs_clockwise()
    {
        var counterClockwise = new List<Point2D> { new(0, 0), new(4, 0), new(4, 3), new(0, 3) };

        IReadOnlyList<Point2D> result = AnnotationRules.Clockwise(counterClockwise);

        OutlineValidator.SignedArea(result).Should().BeLessThan(0);
        result.Should().HaveCount(4);
    }

    [Fact]
    public void A_clockwise_outline_is_left_as_it_is()
    {
        var clockwise = new List<Point2D> { new(0, 0), new(0, 3), new(4, 3), new(4, 0) };

        AnnotationRules.Clockwise(clockwise).Should().Equal(clockwise);
    }

    private static List<IReadOnlyList<double>> Points(params double[][] points)
    {
        var result = new List<IReadOnlyList<double>>();
        foreach (double[] point in points)
        {
            result.Add(point);
        }

        return result;
    }
}
