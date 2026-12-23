// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

/// <summary>The elements a session created do not count in the confirmation thresholds (ADR 0037 section 2).</summary>
public sealed class OwnElementsTests
{
    private static IEnumerable<(long Id, string UniqueId)> Walls(int first, int count) =>
        Enumerable.Range(first, count).Select(i => ((long)i, "u-" + i));

    [Fact]
    public void Elements_the_session_created_are_counted_as_own_and_the_others_are_not()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", Walls(1, 60));

        own.Count("s1", "doc", "g1", Walls(1, 60)).Should().Be(60);
        own.Count("s1", "doc", "g1", Walls(1, 100)).Should().Be(60, "the user's elements stay counted");
        own.Count("s1", "doc", "g1", Walls(1000, 5)).Should().Be(0);
    }

    [Fact]
    public void An_id_with_another_unique_id_is_not_own()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", [(7L, "u-7")]);

        own.Count("s1", "doc", "g1", [(7L, "u-other")]).Should().Be(0, "the id was reused by another element");
    }

    [Fact]
    public void The_same_element_listed_twice_counts_once()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", Walls(1, 3));

        own.Count("s1", "doc", "g1", Walls(1, 3).Concat(Walls(1, 3))).Should().Be(3);
    }

    [Fact]
    public void A_second_session_does_not_own_what_the_first_created()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", Walls(1, 10));

        own.Count("s2", "doc", "g1", Walls(1, 10)).Should().Be(0);
        own.Any("s2", "doc", "g1").Should().BeFalse();
    }

    [Fact]
    public void An_unknown_session_owns_nothing_and_records_nothing()
    {
        var own = new OwnElements();
        own.Add(null, "doc", "g1", Walls(1, 10));
        own.Add(string.Empty, "doc", "g1", Walls(1, 10));

        own.Count(null, "doc", "g1", Walls(1, 10)).Should().Be(0);
        own.Count(string.Empty, "doc", "g1", Walls(1, 10)).Should().Be(0);
    }

    [Fact]
    public void Each_document_has_its_own_elements()
    {
        var own = new OwnElements();
        own.Add("s1", "doc-a", "g1", Walls(1, 10));

        own.Count("s1", "doc-b", "g1", Walls(1, 10)).Should().Be(0);
        own.Count("s1", "doc-a", "g1", Walls(1, 10)).Should().Be(10);
    }

    [Fact]
    public void A_document_opened_again_starts_empty()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", Walls(1, 10));

        own.Count("s1", "doc", "g2", Walls(1, 10)).Should().Be(0, "the document was closed and opened again");
        own.Count("s1", "doc", "g1", Walls(1, 10)).Should().Be(0, "what belonged to the previous open is gone for good");
    }

    [Fact]
    public void Elements_that_an_undo_or_a_delete_removed_are_forgotten_for_every_session()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", Walls(1, 10));
        own.Add("s2", "doc", "g1", Walls(20, 10));

        own.Forget("doc", [1L, 2L, 20L]);

        own.Count("s1", "doc", "g1", Walls(1, 10)).Should().Be(8);
        own.Count("s2", "doc", "g1", Walls(20, 10)).Should().Be(9);
    }

    [Fact]
    public void The_end_of_a_session_forgets_its_elements_only()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", Walls(1, 10));
        own.Add("s2", "doc", "g1", Walls(20, 10));

        own.ForgetSession("s1");

        own.Count("s1", "doc", "g1", Walls(1, 10)).Should().Be(0);
        own.Count("s2", "doc", "g1", Walls(20, 10)).Should().Be(10);
    }

    [Fact]
    public void A_document_can_be_forgotten_for_every_session()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", Walls(1, 10));
        own.Add("s2", "doc", "g1", Walls(20, 10));
        own.Add("s1", "other", "g1", Walls(1, 10));

        own.ForgetDocument("doc");

        own.Any("s1", "doc", "g1").Should().BeFalse();
        own.Any("s2", "doc", "g1").Should().BeFalse();
        own.Any("s1", "other", "g1").Should().BeTrue();
    }

    [Fact]
    public void Past_the_cap_new_elements_are_not_recorded_and_stay_counted()
    {
        var own = new OwnElements();
        own.Add("s1", "doc", "g1", Walls(1, OwnElements.MaxPerDocument));
        own.Add("s1", "doc", "g1", Walls(OwnElements.MaxPerDocument + 1, 10));

        own.Count("s1", "doc", "g1", Walls(OwnElements.MaxPerDocument + 1, 10)).Should().Be(0);
        own.Count("s1", "doc", "g1", Walls(1, 10)).Should().Be(10);
    }

    [Fact]
    public void The_view_of_a_call_reads_and_writes_the_set_of_its_session_and_open()
    {
        var own = new OwnElements();
        var view = new OwnElementView(own, "s1", "doc", "g1");
        view.HasAny.Should().BeFalse();

        view.Add(Walls(1, 5));

        view.HasAny.Should().BeTrue();
        view.Count(Walls(1, 10)).Should().Be(5);
        new OwnElementView(own, "s1", "doc", "g2").Count(Walls(1, 10)).Should().Be(0);
    }
}

/// <summary>The policy leaves out the elements the session created; everything else is as before.</summary>
public sealed class WritePolicyOwnElementsTests
{
    private static PolicyDecision Decide(WriteImpact impact, RiskLevel risk = RiskLevel.Destructive, bool confirm = false) =>
        WritePolicy.Decide(risk, impact, new WriteThresholds(50, 500), confirm);

    [Fact]
    public void Deleting_sixty_own_elements_runs_without_confirmation()
    {
        var impact = new WriteImpact(0, 0, 60, SensitiveDeletedKinds.None, "Delete 60.", OwnDeleteCount: 60);

        Decide(impact).Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void Deleting_sixty_foreign_elements_asks_as_before()
    {
        var impact = new WriteImpact(0, 0, 60, SensitiveDeletedKinds.None, "Delete 60.");

        PolicyDecision decision = Decide(impact);

        decision.Action.Should().Be(PolicyAction.Confirm);
        decision.Reason.Should().Be("Deleting 60 element(s) exceeds the confirmation threshold of 50.");
    }

    [Fact]
    public void A_mixed_deletion_counts_the_foreign_part_and_the_message_gives_both_numbers()
    {
        var impact = new WriteImpact(0, 0, 120, SensitiveDeletedKinds.None, "Delete 120.", OwnDeleteCount: 60);

        PolicyDecision decision = Decide(impact);

        decision.Action.Should().Be(PolicyAction.Confirm);
        decision.Reason.Should().Contain("120").And.Contain("60 created by this session").And.Contain("50");
    }

    [Fact]
    public void A_mixed_deletion_whose_foreign_part_is_small_runs()
    {
        var impact = new WriteImpact(0, 0, 100, SensitiveDeletedKinds.None, "Delete 100.", OwnDeleteCount: 55);

        Decide(impact).Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void Own_elements_never_make_the_count_negative()
    {
        var impact = new WriteImpact(0, 0, 3, SensitiveDeletedKinds.None, "Delete 3.", OwnDeleteCount: 10);

        impact.CountedDelete.Should().Be(0);
    }

    [Fact]
    public void Modifying_own_elements_does_not_upgrade_the_call_but_the_user_elements_do()
    {
        var own = new WriteImpact(0, 800, 0, SensitiveDeletedKinds.None, "Modify 800.", OwnModifyCount: 800);
        var mixed = new WriteImpact(0, 1000, 0, SensitiveDeletedKinds.None, "Modify 1000.", OwnModifyCount: 400);

        PolicyDecision ownDecision = Decide(own, RiskLevel.Write);
        ownDecision.Action.Should().Be(PolicyAction.Run);
        ownDecision.EffectiveRisk.Should().Be(RiskLevel.Write);

        PolicyDecision mixedDecision = Decide(mixed, RiskLevel.Write);
        mixedDecision.Action.Should().Be(PolicyAction.Confirm);
        mixedDecision.EffectiveRisk.Should().Be(RiskLevel.Destructive);
        mixedDecision.Reason.Should().Contain("1000").And.Contain("400 created by this session");
    }

    [Theory]
    [InlineData(SensitiveDeletedKinds.Level)]
    [InlineData(SensitiveDeletedKinds.View)]
    [InlineData(SensitiveDeletedKinds.Sheet)]
    [InlineData(SensitiveDeletedKinds.Family)]
    public void Sensitive_kinds_ask_unless_every_removed_element_is_own(SensitiveDeletedKinds kinds)
    {
        // Own work is free to delete, whatever its kind (0.4); one element that is not own brings the confirmation back.
        Decide(new WriteImpact(0, 0, 1, kinds, "Delete 1.", OwnDeleteCount: 1)).Action.Should().Be(PolicyAction.Run);
        Decide(new WriteImpact(0, 0, 2, kinds, "Delete 2.", OwnDeleteCount: 1)).Action.Should().Be(PolicyAction.Confirm);
    }

    [Fact]
    public void Always_confirm_and_off_charter_are_unchanged()
    {
        var always = new WriteImpact(0, 1, 0, SensitiveDeletedKinds.None, "Save.", AlwaysConfirm: true, OwnModifyCount: 1);
        var offCharter = new WriteImpact(1, 0, 0, SensitiveDeletedKinds.None, "Create.", OffCharterTypeName: "X");

        Decide(always, RiskLevel.Write).Action.Should().Be(PolicyAction.Confirm);
        Decide(offCharter, RiskLevel.Write).Action.Should().Be(PolicyAction.Confirm);
    }

    [Fact]
    public void A_script_stays_refused_when_scripts_are_disabled()
    {
        var impact = new WriteImpact(0, 0, 0, SensitiveDeletedKinds.None, "Script.", OwnDeleteCount: 5);

        Decide(impact, RiskLevel.Script).Action.Should().Be(PolicyAction.Refuse);
    }
}

/// <summary>The cumulative window keeps the own part apart, so that the policy can leave it out there too.</summary>
public sealed class CumulativeOwnElementsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_window_returns_the_own_part_of_what_it_holds()
    {
        var tracker = new CumulativeWriteTracker(() => Start);
        tracker.Record("doc", modified: 10, deleted: 40, ownModified: 10, ownDeleted: 40);
        tracker.Record("doc", modified: 5, deleted: 30, ownModified: 0, ownDeleted: 5);

        RecentWrites recent = tracker.GetRecentWrites("doc", TimeSpan.FromMinutes(10));

        recent.Should().Be(new RecentWrites(15, 70, 10, 45));
        tracker.GetRecent("doc", TimeSpan.FromMinutes(10)).Should().Be((15, 70));
    }

    [Fact]
    public void An_own_part_larger_than_the_whole_is_cut_to_it()
    {
        var tracker = new CumulativeWriteTracker(() => Start);
        tracker.Record("doc", modified: 2, deleted: 3, ownModified: 9, ownDeleted: 9);

        tracker.GetRecentWrites("doc", TimeSpan.FromMinutes(10)).Should().Be(new RecentWrites(2, 3, 2, 3));
    }

    [Fact]
    public void Rebuilding_ones_own_work_again_and_again_never_reaches_the_threshold_but_foreign_elements_do()
    {
        var tracker = new CumulativeWriteTracker(() => Start);
        WriteThresholds thresholds = new WriteThresholds(50, 500);

        // Four rebuilds of 60 own walls, then 40 of the user's elements.
        for (int i = 0; i < 4; i++)
        {
            RecentWrites before = tracker.GetRecentWrites("doc", thresholds.CumulativeWindow);
            var impact = new WriteImpact(60, 0, 60 + before.Deleted, SensitiveDeletedKinds.None, "Rebuild.", OwnDeleteCount: 60 + before.OwnDeleted);
            WritePolicy.Decide(RiskLevel.Destructive, impact, thresholds, confirm: false).Action.Should().Be(PolicyAction.Run);
            tracker.Record("doc", 0, 60, 0, 60);
        }

        RecentWrites recent = tracker.GetRecentWrites("doc", thresholds.CumulativeWindow);
        var foreign = new WriteImpact(0, 0, 40 + recent.Deleted, SensitiveDeletedKinds.None, "Delete 40.", OwnDeleteCount: recent.OwnDeleted);
        WritePolicy.Decide(RiskLevel.Destructive, foreign, thresholds, confirm: false).Action.Should().Be(PolicyAction.Run, "40 is below 50");

        var moreForeign = new WriteImpact(0, 0, 51 + recent.Deleted, SensitiveDeletedKinds.None, "Delete 51.", OwnDeleteCount: recent.OwnDeleted);
        WritePolicy.Decide(RiskLevel.Destructive, moreForeign, thresholds, confirm: false).Action.Should().Be(PolicyAction.Confirm);
    }
}
