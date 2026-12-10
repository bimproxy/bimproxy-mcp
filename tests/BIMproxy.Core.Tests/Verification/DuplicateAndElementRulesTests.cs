// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Verification;

namespace BIMproxy.Core.Tests.Verification;

public sealed class DuplicateAndElementRulesTests
{
    private static WriteCheckIssue? Issue(VerificationFacts f, string code) => Fx.Issue(WriteVerifier.Evaluate(f), code);

    [Fact]
    public void A_touched_element_at_the_place_of_a_neighbour_is_a_duplicate_with_the_touched_one_first()
    {
        var facts = Fx.Facts(touchedCandidates: [Fx.Candidate(7, 1, 2, 3)], neighbourCandidates: [Fx.Candidate(5, 1, 2, 3)]);

        WriteCheckIssue? issue = Issue(facts, WriteCheckCodes.Duplicate);

        issue!.Count.Should().Be(1);
        issue.Items[0].Ids.Should().Equal(7, 5);
        issue.Items[0].At.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Two_touched_elements_at_the_same_place_give_one_item()
    {
        var facts = Fx.Facts(touchedCandidates: [Fx.Candidate(7, 1, 2), Fx.Candidate(5, 1, 2)]);

        Issue(facts, WriteCheckCodes.Duplicate)!.Items.Should().ContainSingle().Which.Ids.Should().Equal(5, 7);
    }

    [Fact]
    public void Curve_candidates_are_duplicates_when_the_ends_match_in_either_order()
    {
        var facts = Fx.Facts(touchedCandidates: [Fx.CurveCandidate(1, 0, 0, 5, 1)], neighbourCandidates: [Fx.CurveCandidate(2, 5, 1, 0, 0)]);

        Issue(facts, WriteCheckCodes.Duplicate)!.Items[0].Ids.Should().Equal(1, 2);
    }

    [Fact]
    public void The_same_place_with_another_type_or_category_is_not_a_duplicate()
    {
        Issue(Fx.Facts(touchedCandidates: [Fx.Candidate(1, 0, 0, type: 1)], neighbourCandidates: [Fx.Candidate(2, 0, 0, type: 2)]), WriteCheckCodes.Duplicate).Should().BeNull();
        Issue(Fx.Facts(touchedCandidates: [Fx.Candidate(1, 0, 0, category: 10)], neighbourCandidates: [Fx.Candidate(2, 0, 0, category: 11)]), WriteCheckCodes.Duplicate).Should().BeNull();
    }

    [Theory]
    [InlineData(0.0005, true)]
    [InlineData(0.002, false)]
    public void The_default_tolerance_of_find_duplicates_applies(double shift, bool fires) =>
        (Issue(Fx.Facts(touchedCandidates: [Fx.Candidate(1, 0, 0)], neighbourCandidates: [Fx.Candidate(2, shift, 0)]), WriteCheckCodes.Duplicate) is not null).Should().Be(fires);

    [Fact]
    public void Duplicates_among_neighbours_only_are_not_reported()
    {
        var facts = Fx.Facts(touchedCandidates: [Fx.Candidate(1, 50, 50)], neighbourCandidates: [Fx.Candidate(2, 0, 0), Fx.Candidate(3, 0, 0)]);

        Issue(facts, WriteCheckCodes.Duplicate).Should().BeNull();
    }

    [Fact]
    public void A_touched_element_in_both_lists_is_not_its_own_duplicate()
    {
        var c = Fx.Candidate(1, 0, 0);

        Issue(Fx.Facts(touchedCandidates: [c], neighbourCandidates: [c]), WriteCheckCodes.Duplicate).Should().BeNull();
    }

    [Fact]
    public void A_placed_room_without_area_is_not_enclosed_and_an_enclosed_or_unplaced_one_is_not()
    {
        var facts = Fx.Facts(rooms: [new RoomFact(1, true, 0), new RoomFact(2, true, 12.5), new RoomFact(3, false, 0), new RoomFact(4, true, 0)]);

        WriteCheckIssue? issue = Issue(facts, WriteCheckCodes.RoomNotEnclosed);

        issue!.Count.Should().Be(2);
        issue.Items.Select(i => i.Ids[0]).Should().Equal(1, 4);
    }

    [Fact]
    public void A_room_without_location_is_not_placed_and_is_not_also_not_enclosed()
    {
        var facts = Fx.Facts(rooms: [new RoomFact(3, false, 0), new RoomFact(2, true, 9)]);

        Issue(facts, WriteCheckCodes.RoomNotPlaced)!.Items.Should().ContainSingle().Which.Ids.Should().Equal(3);
        Issue(facts, WriteCheckCodes.RoomNotEnclosed).Should().BeNull();
    }

    [Fact]
    public void A_hosted_instance_without_host_and_an_element_without_level_are_reported()
    {
        var facts = Fx.Facts(hosted: [new HostedFact(1, false), new HostedFact(2, true)], levelBased: [new LevelBasedFact(3, false), new LevelBasedFact(4, true)]);

        Issue(facts, WriteCheckCodes.HostMissing)!.Items.Should().ContainSingle().Which.Ids.Should().Equal(1);
        Issue(facts, WriteCheckCodes.NoLevel)!.Items.Should().ContainSingle().Which.Ids.Should().Equal(3);
    }

    [Fact]
    public void Correct_hosts_levels_and_rooms_give_ok()
    {
        var facts = Fx.Facts(
            rooms: [new RoomFact(1, true, 10)],
            hosted: [new HostedFact(2, true)],
            levelBased: [new LevelBasedFact(3, true)],
            examined: 3);

        WriteCheck? check = WriteVerifier.Evaluate(facts);

        check.Should().NotBeNull();
        check!.Ok.Should().BeTrue();
        check.Checked.Should().Be(3);
        check.Issues.Should().BeNull();
        check.Skipped.Should().BeNull();
    }
}
