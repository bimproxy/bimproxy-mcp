// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Verification;

namespace BIMproxy.Core.Tests.Verification;

public sealed class OffAxisRuleTests
{
    public static TheoryData<double> Rotations => new() { 0, 17.3, -123.4 };

    private static WriteCheckIssue? OffAxis(VerificationFacts f) => Fx.Issue(WriteVerifier.Evaluate(f), WriteCheckCodes.OffAxis);

    // Grids at rot and rot + 90; a wall of length 'len' turned by 'off' degrees from the first.
    private static VerificationFacts Case(double rot, double off, double len = 5, double gridOffset = 0)
    {
        var wall = Fx.Wall(1, 0, 0, len, 0, rot + off);
        return Fx.Walls([wall], null, [Fx.Grid(10, rot + gridOffset), Fx.Grid(11, rot + gridOffset + 90)]);
    }

    [Theory]
    [MemberData(nameof(Rotations))]
    public void A_wall_half_a_degree_off_the_grid_is_reported_with_the_angle(double rot)
    {
        WriteCheckIssue? issue = OffAxis(Case(rot, 0.5));

        issue!.Items.Should().ContainSingle().Which.Ids.Should().Equal(1);
        issue.Items[0].Measure.Should().BeApproximately(0.5, 1e-3);
    }

    [Theory]
    [MemberData(nameof(Rotations))]
    public void The_angle_is_the_same_on_either_side_and_on_the_second_grid_direction(double rot)
    {
        OffAxis(Case(rot, -0.5))!.Items[0].Measure.Should().BeApproximately(0.5, 1e-3);
        OffAxis(Case(rot, 90.3))!.Items[0].Measure.Should().BeApproximately(0.3, 1e-3);
        OffAxis(Case(rot, 180.3))!.Items[0].Measure.Should().BeApproximately(0.3, 1e-3);
    }

    [Fact]
    public void A_reversed_wall_and_a_reversed_grid_vector_give_the_same_answer()
    {
        var wall = Fx.Wall(1, 5, 0, 0, 0, 0.5);
        OffAxis(Fx.Walls([wall], null, [new GridFact(10, -1, 0)]))!.Items[0].Measure.Should().BeApproximately(0.5, 1e-3);
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(0.005, false)]
    [InlineData(0.0099, false)]
    [InlineData(0.0101, true)]
    [InlineData(0.99, true)]
    [InlineData(1.01, false)]
    [InlineData(5.0, false)]
    public void The_limits_are_a_hundredth_of_a_degree_and_one_degree(double off, bool fires) =>
        (OffAxis(Case(17.3, off)) is not null).Should().Be(fires);

    [Theory]
    [MemberData(nameof(Rotations))]
    public void A_clearly_oblique_wall_is_not_off_axis(double rot) =>
        OffAxis(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, rot + 17.3)], null, [Fx.Grid(10, rot), Fx.Grid(11, rot + 90)])).Should().BeNull();

    [Fact]
    public void Without_a_grid_nothing_fires() =>
        OffAxis(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 0.5)])).Should().BeNull();

    [Fact]
    public void A_wall_parallel_to_one_of_the_grids_is_not_off_axis()
    {
        // The two grids are 0.5 degrees apart: the wall is exactly on the second one.
        var wall = Fx.Wall(1, 0, 0, 5, 0, 0.5);
        OffAxis(Fx.Walls([wall], null, [Fx.Grid(10, 0), Fx.Grid(11, 0.5)])).Should().BeNull();
    }

    [Theory]
    [InlineData(0.19, false)]
    [InlineData(0.21, true)]
    public void Walls_shorter_than_twenty_centimetres_are_ignored(double length, bool fires) =>
        (OffAxis(Case(17.3, 0.5, length)) is not null).Should().Be(fires);

    [Fact]
    public void Curved_zero_length_and_neighbour_walls_are_ignored()
    {
        var grids = new[] { Fx.Grid(10, 0) };
        OffAxis(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 0.5, straight: false)], null, grids)).Should().BeNull();
        OffAxis(Fx.Walls([Fx.Wall(1, 0, 0, 0, 0)], null, grids)).Should().BeNull();
        OffAxis(Fx.Walls([Fx.Wall(2, 0, 0, 5, 0)], [Fx.Wall(1, 0, 0, 5, 0, 0.5)], grids)).Should().BeNull();
        OffAxis(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 0.5)], null, [new GridFact(10, 0, 0)])).Should().BeNull();
    }
}
