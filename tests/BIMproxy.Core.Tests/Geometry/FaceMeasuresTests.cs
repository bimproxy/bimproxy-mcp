// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class FaceMeasuresTests
{
    [Theory]
    [InlineData(0, 0, 1, 0)]
    [InlineData(0, 0, -1, 0)]
    [InlineData(1, 0, 0, 90)]
    [InlineData(0, -2, 0, 90)]
    [InlineData(0.5, 0, 0.8660254037844386, 30)]
    [InlineData(0, 0.5, -0.8660254037844386, 30)]
    [InlineData(1, 0, 1, 45)]
    public void Slope_is_the_angle_to_the_horizontal(double nx, double ny, double nz, double expected) =>
        FaceMeasures.SlopeDegrees(nx, ny, nz).Should().BeApproximately(expected, 1e-4);

    [Fact]
    public void Slope_of_a_normal_that_rounds_just_above_one_does_not_overflow_acos() =>
        FaceMeasures.SlopeDegrees(0, 0, 1.0000000000000002).Should().Be(0);

    [Fact]
    public void Slope_of_a_null_normal_is_not_a_number() =>
        double.IsNaN(FaceMeasures.SlopeDegrees(0, 0, 0)).Should().BeTrue();

    [Fact]
    public void Largest_faces_come_first_and_are_capped_keeping_the_reading_order_of_equal_areas()
    {
        (string Name, double Area)[] faces = [("a", 2), ("b", 9), ("c", 2), ("d", 5), ("e", 2)];

        FaceMeasures.LargestFirst(faces, f => f.Area, 4).Select(f => f.Name).Should().Equal("b", "d", "a", "c");
        FaceMeasures.LargestFirst(faces, f => f.Area, 400).Should().HaveCount(5);
    }

    [Theory]
    [InlineData(40, 1, 500, 40)]
    [InlineData(40, 10, 500, 40)]
    [InlineData(40, 50, 500, 10)]
    [InlineData(400, 2, 500, 250)]
    [InlineData(400, 1, 500, 400)]
    [InlineData(40, 500, 500, FaceMeasures.MinFacesPerElement)]
    [InlineData(3, 50, 500, 3)]
    public void Faces_per_element_share_the_budget_of_the_call(int requested, int elements, int budget, int expected) =>
        FaceMeasures.FacesPerElement(requested, elements, budget).Should().Be(expected);

    [Fact]
    public void Elevation_range_follows_the_lowest_and_highest_and_ignores_non_finite_values()
    {
        var range = new ElevationRange();
        range.HasValue.Should().BeFalse();

        range.Add(2.5);
        range.Add(double.NaN);
        range.Add(-1);
        range.Add(double.PositiveInfinity);
        range.Add(7);

        range.HasValue.Should().BeTrue();
        range.Min.Should().Be(-1);
        range.Max.Should().Be(7);

        var other = new ElevationRange();
        other.Add(9);
        other.Add(0);
        range.Add(other);
        range.Add(new ElevationRange());

        range.Min.Should().Be(-1);
        range.Max.Should().Be(9);
    }
}
