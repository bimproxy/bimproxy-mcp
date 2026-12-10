// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Verification;

namespace BIMproxy.Core.Tests.Verification;

public sealed class OverlapRuleTests
{
    public static TheoryData<double> Rotations => new() { 0, 17.3, -123.4 };

    private static WriteCheckIssue? Overlap(VerificationFacts f) => Fx.Issue(WriteVerifier.Evaluate(f), WriteCheckCodes.Overlap);

    [Theory]
    [MemberData(nameof(Rotations))]
    public void A_touched_wall_overlapping_a_neighbour_is_reported_with_the_common_length(double rot)
    {
        var touched = Fx.Wall(1, 0, 0, 5, 0, rot);
        var neighbour = Fx.Wall(2, 3, 0, 8, 0, rot);

        WriteCheckIssue? issue = Overlap(Fx.Walls([touched], [neighbour]));

        issue.Should().NotBeNull();
        issue!.Count.Should().Be(1);
        issue.Items[0].Ids.Should().Equal(1, 2);
        issue.Items[0].Measure.Should().BeApproximately(2, 1e-3);
    }

    [Theory]
    [MemberData(nameof(Rotations))]
    public void Two_touched_walls_that_overlap_give_one_item(double rot)
    {
        WriteCheckIssue? issue = Overlap(Fx.Walls([Fx.Wall(2, 3, 0, 8, 0, rot), Fx.Wall(1, 0, 0, 5, 0, rot)]));

        issue!.Count.Should().Be(1);
        issue.Items.Should().ContainSingle().Which.Ids.Should().Equal(1, 2);
    }

    [Fact]
    public void An_opposite_direction_wall_on_the_same_line_overlaps()
    {
        Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [Fx.Wall(2, 8, 0, 3, 0, 17.3)]))!.Items[0].Measure.Should().BeApproximately(2, 1e-3);
    }

    [Theory]
    [MemberData(nameof(Rotations))]
    public void Walls_end_to_end_do_not_overlap(double rot) =>
        Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, rot)], [Fx.Wall(2, 5, 0, 10, 0, rot)])).Should().BeNull();

    [Theory]
    [MemberData(nameof(Rotations))]
    public void Stacked_walls_whose_heights_do_not_intersect_do_not_overlap(double rot) =>
        Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, rot, 0, 3)], [Fx.Wall(2, 0, 0, 5, 0, rot, 3, 6)])).Should().BeNull();

    [Fact]
    public void Walls_whose_heights_intersect_partly_overlap() =>
        Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3, 0, 3)], [Fx.Wall(2, 0, 0, 5, 0, 17.3, 2.5, 6)])).Should().NotBeNull();

    [Theory]
    [MemberData(nameof(Rotations))]
    public void Crossing_walls_do_not_overlap(double rot) =>
        Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, rot)], [Fx.Wall(2, 2.5, -2, 2.5, 2, rot)])).Should().BeNull();

    [Fact]
    public void A_parallel_wall_beside_is_not_an_overlap() =>
        Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [Fx.Wall(2, 0, 0.3, 5, 0.3, 17.3)])).Should().BeNull();

    [Theory]
    [InlineData(0.0099, true)]
    [InlineData(0.0101, false)]
    public void The_axis_distance_limit_is_one_centimetre(double offset, bool fires) =>
        (Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [Fx.Wall(2, 1, offset, 6, offset, 17.3)])) is not null).Should().Be(fires);

    [Theory]
    [InlineData(0.09, true)]
    [InlineData(0.11, false)]
    public void The_angle_limit_is_a_tenth_of_a_degree(double degrees, bool fires)
    {
        // A one metre wall turned about its start keeps both ends within a centimetre of the axis: only the angle tells.
        var turned = Fx.Wall(2, 0, 0, 1, 0, 17.3 + degrees);
        (Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [turned])) is not null).Should().Be(fires);
    }

    [Theory]
    [InlineData(0.051, true)]
    [InlineData(0.049, false)]
    public void The_common_length_must_exceed_five_centimetres(double common, bool fires) =>
        (Overlap(Fx.Walls([Fx.Wall(1, 0, 0, 5, 0, 17.3)], [Fx.Wall(2, 5 - common, 0, 9, 0, 17.3)])) is not null).Should().Be(fires);

    [Fact]
    public void Curved_zero_length_and_flat_walls_are_ignored()
    {
        var touched = Fx.Wall(1, 0, 0, 5, 0);
        Overlap(Fx.Walls([touched], [Fx.Wall(2, 0, 0, 5, 0, straight: false)])).Should().BeNull();
        Overlap(Fx.Walls([touched], [Fx.Wall(3, 1, 0, 1, 0)])).Should().BeNull();
        Overlap(Fx.Walls([Fx.Wall(4, 1, 0, 1, 0)], [touched])).Should().BeNull();
        Overlap(Fx.Walls([Fx.Wall(5, 0, 0, 5, 0, straight: false)], [touched])).Should().BeNull();
    }

    [Fact]
    public void A_neighbour_is_never_the_subject()
    {
        Overlap(Fx.Walls([Fx.Wall(1, 20, 0, 25, 0)], [Fx.Wall(2, 0, 0, 5, 0), Fx.Wall(3, 3, 0, 8, 0)])).Should().BeNull();
    }

    [Fact]
    public void Long_walls_and_far_away_walls_are_found_or_ignored_correctly()
    {
        var touched = Fx.Wall(1, -400, 0, 400, 0, 17.3);
        var far = Fx.Wall(2, 300, 0, 450, 0, 17.3);
        var elsewhere = Fx.Wall(3, 0, 5000, 5, 5000, 17.3);

        WriteCheckIssue? issue = Overlap(Fx.Walls([touched], [far, elsewhere]));

        issue!.Items.Should().ContainSingle().Which.Ids.Should().Equal(1, 2);
        issue.Items[0].Measure.Should().BeApproximately(100, 1e-2);
    }
}
