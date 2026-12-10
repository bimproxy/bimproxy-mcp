// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Verification;

namespace BIMproxy.Core.Tests.Verification;

public sealed class NearMissRuleTests
{
    public static TheoryData<double> Rotations => new() { 0, 17.3, -123.4 };

    private static WriteCheckIssue? Near(VerificationFacts f) => Fx.Issue(WriteVerifier.Evaluate(f), WriteCheckCodes.WallEndNearMiss);

    // Wall 1 runs from (0,0) to (5,0). A wall of thickness 0.2 across at x = 5 + gap + 0.1 has its near face at 5 + gap.
    private static WallFact Across(long id, double gap, double rot, double baseZ = 0, double topZ = 3, double thickness = 0.2) =>
        Fx.Wall(id, 5 + gap + (thickness / 2), -2, 5 + gap + (thickness / 2), 2, rot, baseZ, topZ, thickness);

    [Theory]
    [MemberData(nameof(Rotations))]
    public void A_free_end_that_stops_short_of_a_wall_is_reported_with_the_gap_and_the_end(double rot)
    {
        WriteCheckIssue? issue = Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, rot)], [Across(2, 0.2, rot)]));

        issue.Should().NotBeNull();
        issue!.Items.Should().ContainSingle();
        issue.Items[0].Ids.Should().Equal(1, 2);
        issue.Items[0].Measure.Should().BeApproximately(0.2, 1e-3);
        (double ex, double ey) = Fx.Rotate(5, 0, rot);
        issue.Items[0].At.Should().NotBeNull();
        issue.Items[0].At![0].Should().BeApproximately(ex, 1e-3);
        issue.Items[0].At![1].Should().BeApproximately(ey, 1e-3);
    }

    [Theory]
    [MemberData(nameof(Rotations))]
    public void The_start_of_a_wall_is_an_end_too(double rot)
    {
        // The wall is drawn from right to left: its start is the free end.
        WriteCheckIssue? issue = Near(Fx.Walls([Fx.Wall(1, 5, 0, 0, 0, rot)], [Across(2, 0.2, rot)]));

        issue!.Items[0].Measure.Should().BeApproximately(0.2, 1e-3);
    }

    [Theory]
    [MemberData(nameof(Rotations))]
    public void Two_touched_walls_report_the_end_that_is_short(double rot)
    {
        WriteCheckIssue? issue = Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, rot), Across(2, 0.1, rot)]));

        issue!.Count.Should().Be(1);
        issue.Items[0].Ids.Should().Equal(1, 2);
    }

    [Fact]
    public void A_joined_end_is_not_reported() =>
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3, joinedEnd: true)], [Across(2, 0.2, 17.3)])).Should().BeNull();

    [Fact]
    public void Only_the_joined_side_is_excused()
    {
        // Start joined, end free: the end is still reported.
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3, joinedStart: true)], [Across(2, 0.2, 17.3)])).Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(Rotations))]
    public void A_parallel_wall_beside_the_end_is_not_ahead_of_it(double rot) =>
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, rot)], [Fx.Wall(2, 4, 0.3, 9, 0.3, rot)])).Should().BeNull();

    [Fact]
    public void A_collinear_wall_ahead_with_a_gap_is_a_near_miss() =>
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [Fx.Wall(2, 5.1, 0, 9, 0, 17.3)]))!.Items[0].Measure.Should().BeApproximately(0.1, 1e-3);

    [Fact]
    public void A_wall_behind_a_joined_start_is_not_reported() =>
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3, joinedStart: true, joinedEnd: true)], [Across(2, 0.2, 17.3)])).Should().BeNull();

    [Theory]
    [InlineData(0.0011, true)]
    [InlineData(0.0009, false)]
    [InlineData(0.49, true)]
    [InlineData(0.51, false)]
    public void The_gap_goes_from_one_millimetre_to_fifty_centimetres(double gap, bool fires) =>
        (Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3, joinedStart: true)], [Across(2, gap, 17.3)])) is not null).Should().Be(fires);

    [Fact]
    public void Walls_on_levels_whose_heights_do_not_intersect_are_ignored() =>
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3, 0, 3)], [Across(2, 0.2, 17.3, 3, 6)])).Should().BeNull();

    [Fact]
    public void An_end_that_sits_in_the_body_of_a_wall_is_not_reported() =>
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [Across(2, -0.15, 17.3)])).Should().BeNull();

    [Fact]
    public void An_end_that_touches_a_wall_hides_the_walls_behind_it()
    {
        // Wall 2 is touched by the end (not joined); wall 3 is 0.3 m behind wall 2: not a near miss.
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [Across(2, 0, 17.3), Across(3, 0.4, 17.3)])).Should().BeNull();
    }

    [Fact]
    public void The_nearest_wall_is_the_one_named()
    {
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0)], [Across(3, 0.4, 0), Across(2, 0.1, 0)]))!.Items[0].Ids.Should().Equal(1, 2);
    }

    [Fact]
    public void A_wall_whose_body_is_missed_by_a_few_millimetres_is_not_ahead()
    {
        // The wall across spans y -2..-0.2: the axis of wall 1 (y = 0) passes beside it.
        var beside = Fx.Wall(2, 5.3, -2, 5.3, -0.2, 17.3);
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [beside])).Should().BeNull();
    }

    [Fact]
    public void Curved_zero_length_and_neighbour_subjects_are_ignored()
    {
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, straight: false)], [Across(2, 0.2, 0)])).Should().BeNull();
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 0, 0)], [Across(2, 0.2, 0)])).Should().BeNull();
        Near(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0)], [Across(2, 0.2, 0) with { IsStraight = false }])).Should().BeNull();
        Near(Fx.Walls([Fx.Wall(9, 30, 30, 35, 30)], [Fx.Wall(1, 0, 0, 5, 0), Across(2, 0.2, 0)])).Should().BeNull();
    }
}
