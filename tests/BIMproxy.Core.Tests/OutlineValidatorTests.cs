// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests;

/// <summary>Tests of <see cref="OutlineValidator"/>: outlines are checked before Revit sees them.</summary>
public sealed class OutlineValidatorTests
{
    private const double Tolerance = 0.0008;

    [Fact]
    public void A_rectangle_is_accepted_and_a_repeated_closing_point_is_removed()
    {
        IReadOnlyList<Point2D> points = OutlineValidator.Validate(Points([0, 0], [10, 0], [10, 8], [0, 8], [0, 0]), Tolerance);

        points.Should().HaveCount(4);
        OutlineValidator.SignedArea(points).Should().BeApproximately(80, 1e-9);
    }

    [Fact]
    public void A_clockwise_l_shape_is_accepted_with_a_negative_area()
    {
        IReadOnlyList<Point2D> points = OutlineValidator.Validate(Points([0, 0], [0, 6], [3, 6], [3, 3], [6, 3], [6, 0]), Tolerance);

        OutlineValidator.SignedArea(points).Should().BeApproximately(-27, 1e-9);
    }

    [Theory]
    [MemberData(nameof(InvalidOutlines))]
    public void Invalid_outlines_are_refused_with_a_clear_message(IReadOnlyList<IReadOnlyList<double>>? outline, string expected)
    {
        BimproxyException error = FluentActions.Invoking(() => OutlineValidator.Validate(outline, Tolerance)).Should().Throw<BimproxyException>().Which;

        error.Code.Should().Be("invalid_arguments");
        error.Message.Should().Contain(expected);
    }

    public static TheoryData<IReadOnlyList<IReadOnlyList<double>>?, string> InvalidOutlines() => new()
    {
        { null, "at least 3 points" },
        { Points([0, 0], [1, 1]), "at least 3 points" },
        { Points([0, 0], [1, 0], [0, 0]), "at least 3 distinct points" },
        { Points([0, 0], [4, 4], [4, 0], [0, 4]), "crosses itself" },
        { Points([0, 0], [5, 0], [10, 0]), "flat" },
        { Points([0, 0], [5, 0], [5, 0.0001], [5, 5]), "too close" },
        { Points([0, 0], [5, double.NaN], [5, 5]), "two finite numbers" },
        { new List<IReadOnlyList<double>> { new[] { 0.0, 0.0 }, new[] { 1.0 }, new[] { 1.0, 1.0 } }, "two finite numbers" },
        { Points([0, 0], [6, 0], [6, 6], [3, 0], [0, 6]), "crosses itself" },
    };

    [Fact]
    public void FindSelfCrossing_names_the_two_crossing_edges_and_accepts_simple_polygons()
    {
        OutlineValidator.FindSelfCrossing([new(0, 0), new(4, 4), new(4, 0), new(0, 4)]).Should().Be((0, 2));
        OutlineValidator.FindSelfCrossing([new(0, 0), new(6, 0), new(6, 6), new(0, 6)]).Should().BeNull();
        OutlineValidator.FindSelfCrossing([new(0, 0), new(6, 0), new(6, 3), new(3, 3), new(3, 6), new(0, 6)]).Should().BeNull();
    }

    [Fact]
    public void The_crossing_message_names_the_edges()
    {
        BimproxyException error = Assert.Throws<BimproxyException>(() => OutlineValidator.Validate(Points([0, 0], [4, 4], [4, 0], [0, 4]), Tolerance));

        error.Message.Should().Contain("edge 1 crosses edge 3");
    }

    private static List<IReadOnlyList<double>> Points(params double[][] points) => [.. points];
}
