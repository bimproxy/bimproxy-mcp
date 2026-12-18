// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>The points of a toposolid: count, shape, one per place, inside the outline.</summary>
public sealed class TerrainPointsTests
{
    private static readonly List<Point2D> Square = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)];

    [Fact]
    public void Four_corner_points_are_accepted_on_the_outline_and_keep_their_order()
    {
        IReadOnlyList<TerrainPoint> points = TerrainPoints.Validate([[0, 0, 5], [10, 0, 5.4], [10, 10, 5.4], [0, 10, 5]], Square);

        points.Should().Equal(new TerrainPoint(0, 0, 5), new TerrainPoint(10, 0, 5.4), new TerrainPoint(10, 10, 5.4), new TerrainPoint(0, 10, 5));
    }

    [Fact]
    public void A_point_inside_is_accepted_without_an_outline_check_when_none_is_given()
    {
        TerrainPoints.Validate([[1, 1, 0], [2, 2, 0], [3, 1, 0]], outline: null).Should().HaveCount(3);
    }

    [Fact]
    public void Points_outside_the_outline_are_refused_with_their_indexes()
    {
        Action act = () => TerrainPoints.Validate([[0, 0, 5], [12, 5, 5], [5, 5, 5], [5, -1, 5]], Square);

        BimproxyException error = act.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Message.Should().Contain("points[1]").And.Contain("points[3]").And.NotContain("points[2]").And.Contain("2 point(s)");
    }

    [Fact]
    public void A_point_just_inside_the_tolerance_of_an_edge_counts_as_on_it()
    {
        TerrainPoints.Validate([[5, -0.0005, 1], [5, 5, 1], [9, 9, 1]], Square).Should().HaveCount(3);
        Action act = () => TerrainPoints.Validate([[5, -0.01, 1], [5, 5, 1], [9, 9, 1]], Square);
        act.Should().Throw<BimproxyException>().Which.Message.Should().Contain("points[0]");
    }

    [Fact]
    public void A_concave_outline_refuses_a_point_in_its_notch()
    {
        List<Point2D> l = [new(0, 0), new(6, 0), new(6, 3), new(3, 3), new(3, 6), new(0, 6)];

        Action act = () => TerrainPoints.Validate([[1, 1, 0], [5, 1, 0], [5, 5, 0]], l);

        act.Should().Throw<BimproxyException>().Which.Message.Should().Contain("points[2]");
    }

    [Fact]
    public void Fewer_than_three_or_more_than_5000_points_are_refused()
    {
        Action few = () => TerrainPoints.Validate([[0, 0, 0], [1, 1, 0]], Square);
        few.Should().Throw<BimproxyException>().Which.Message.Should().Contain("3 to 5000");

        IReadOnlyList<IReadOnlyList<double>> many = [.. Enumerable.Range(0, 5001).Select(i => (IReadOnlyList<double>)[i % 100 * 0.1, i / 100 * 0.1, 0])];
        Action tooMany = () => TerrainPoints.Validate(many, null);
        tooMany.Should().Throw<BimproxyException>().Which.Message.Should().Contain("3 to 5000");

        Action none = () => TerrainPoints.Validate(null, Square);
        none.Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Exactly_5000_points_are_accepted()
    {
        IReadOnlyList<IReadOnlyList<double>> many = [.. Enumerable.Range(0, 5000).Select(i => (IReadOnlyList<double>)[(i % 100 * 0.1) + 0.01, (i / 100 * 0.1) + 0.01, i])];

        TerrainPoints.Validate(many, null).Should().HaveCount(5000);
    }

    [Fact]
    public void A_point_that_is_not_three_finite_numbers_is_refused_with_its_index()
    {
        Action twoValues = () => TerrainPoints.Validate([[0, 0, 0], [1, 1], [2, 2, 2]], Square);
        twoValues.Should().Throw<BimproxyException>().Which.Message.Should().Contain("points[1]");

        Action notFinite = () => TerrainPoints.Validate([[0, 0, 0], [1, 1, double.NaN], [2, 2, 2]], Square);
        notFinite.Should().Throw<BimproxyException>().Which.Message.Should().Contain("points[1]");
    }

    [Fact]
    public void Two_points_at_the_same_place_in_plan_are_refused_even_at_different_elevations()
    {
        Action act = () => TerrainPoints.Validate([[1, 1, 0], [5, 5, 0], [1, 1.0004, 3]], Square);

        act.Should().Throw<BimproxyException>().Which.Message.Should().Contain("points[0]").And.Contain("points[2]").And.Contain("same place");
    }
}
