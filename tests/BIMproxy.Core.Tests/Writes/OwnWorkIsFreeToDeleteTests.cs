// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

/// <summary>A deletion whose every removed element the session created runs without confirmation and without a card.</summary>
public sealed class OwnWorkIsFreeToDeleteTests
{
    private static readonly ApprovalModeSettings NewDefaults = ApprovalModeSettings.Default with { Enabled = true };
    private static readonly ApprovalModeSettings ScopeAll = ApprovalModeSettings.Default with { Enabled = true, DestructiveScope = ApprovalDestructiveScope.All };

    private static PolicyDecision Decide(WriteImpact impact, ApprovalModeSettings approval, bool confirm = false, bool approvedInRevit = false) =>
        WritePolicy.Decide(RiskLevel.Destructive, impact, WriteThresholds.Default, confirm, approvalMode: approval, approvedInRevit: approvedInRevit);

    [Fact]
    public void The_rule_holds_only_when_every_removed_element_is_own_and_nothing_else_needs_a_human()
    {
        new WriteImpact(0, 0, 11, SensitiveDeletedKinds.Level, "s", OwnDeleteCount: 11).IsAllOwnDeletion.Should().BeTrue();
        new WriteImpact(0, 0, 11, SensitiveDeletedKinds.Level, "s", OwnDeleteCount: 10).IsAllOwnDeletion.Should().BeFalse("one removed element is not own");
        new WriteImpact(0, 0, 0, SensitiveDeletedKinds.None, "s").IsAllOwnDeletion.Should().BeFalse("nothing is deleted");
        new WriteImpact(0, 0, 4, SensitiveDeletedKinds.None, "s", AlwaysConfirm: true, OwnDeleteCount: 4).IsAllOwnDeletion.Should().BeFalse("an always-confirm operation such as the purge");
        new WriteImpact(1, 0, 4, SensitiveDeletedKinds.None, "s", OwnDeleteCount: 4).IsAllOwnDeletion.Should().BeFalse("it also creates");
        new WriteImpact(0, 3, 4, SensitiveDeletedKinds.None, "s", OwnDeleteCount: 4, OwnModifyCount: 2).IsAllOwnDeletion.Should().BeFalse("it modifies elements that are not own");
        new WriteImpact(0, 3, 4, SensitiveDeletedKinds.None, "s", OwnDeleteCount: 4, OwnModifyCount: 3).IsAllOwnDeletion.Should().BeTrue();
        new WriteImpact(0, 0, 4, SensitiveDeletedKinds.None, "s", OffCharterTypeName: "X", OwnDeleteCount: 4).IsAllOwnDeletion.Should().BeFalse();
    }

    [Theory]
    [InlineData(ApprovalDestructiveScope.NeedsHuman)]
    [InlineData(ApprovalDestructiveScope.All)]
    public void An_own_level_with_its_dependents_is_deleted_with_no_confirmation_and_no_card(ApprovalDestructiveScope scope)
    {
        var level = new WriteImpact(0, 0, 11, SensitiveDeletedKinds.Level | SensitiveDeletedKinds.View, "Delete 1 level.", OwnDeleteCount: 11);

        foreach (bool confirm in new[] { false, true })
        {
            PolicyDecision decision = Decide(level, ApprovalModeSettings.Default with { Enabled = true, DestructiveScope = scope }, confirm);
            decision.Action.Should().Be(PolicyAction.Run);
            decision.RequiresRevitApproval.Should().BeFalse();
            decision.Reason.Should().BeNull();
            decision.OwnElementsOnly.Should().BeTrue("a level would have needed a human");
        }
    }

    [Fact]
    public void An_own_level_is_free_with_approval_off_and_with_a_client_that_cannot_ask()
    {
        var level = new WriteImpact(0, 0, 11, SensitiveDeletedKinds.Level, "Delete 1 level.", OwnDeleteCount: 11);
        Decide(level, ApprovalModeSettings.Legacy).Action.Should().Be(PolicyAction.Run);
        Decide(level, new ApprovalModeSettings(Enabled: false)).OwnElementsOnly.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_removed_element_that_is_not_own_brings_the_current_rules_back(bool scopeAll)
    {
        var level = new WriteImpact(0, 0, 11, SensitiveDeletedKinds.Level, "Delete 1 level.", OwnDeleteCount: 10);

        PolicyDecision card = Decide(level, scopeAll ? ScopeAll : NewDefaults);
        card.Action.Should().Be(PolicyAction.Confirm);
        card.RequiresRevitApproval.Should().BeTrue();
        card.OwnElementsOnly.Should().BeFalse();

        PolicyDecision chat = Decide(level, ApprovalModeSettings.Legacy);
        chat.Action.Should().Be(PolicyAction.Confirm);
        chat.Reason.Should().Contain("level");
        Decide(level, ApprovalModeSettings.Legacy, confirm: true).Action.Should().Be(PolicyAction.Run);
    }

    [Theory]
    [InlineData(ApprovalDestructiveScope.NeedsHuman)]
    [InlineData(ApprovalDestructiveScope.All)]
    public void The_purge_of_own_elements_still_asks(ApprovalDestructiveScope scope)
    {
        var purge = new WriteImpact(0, 0, 4, SensitiveDeletedKinds.None, "Purge 4 unused elements.", AlwaysConfirm: true, OwnDeleteCount: 4);

        PolicyDecision decision = Decide(purge, ApprovalModeSettings.Default with { Enabled = true, DestructiveScope = scope }, confirm: true);
        decision.Action.Should().Be(PolicyAction.Confirm);
        decision.RequiresRevitApproval.Should().BeTrue();
        Decide(purge, ApprovalModeSettings.Legacy).Action.Should().Be(PolicyAction.Confirm);
    }

    [Theory]
    [InlineData(ApprovalDestructiveScope.NeedsHuman)]
    [InlineData(ApprovalDestructiveScope.All)]
    public void Above_the_threshold_an_all_own_deletion_is_free_and_one_foreign_element_is_not(ApprovalDestructiveScope scope)
    {
        ApprovalModeSettings approval = ApprovalModeSettings.Default with { Enabled = true, DestructiveScope = scope };

        PolicyDecision allOwn = Decide(new WriteImpact(0, 0, 60, SensitiveDeletedKinds.None, "Delete 60.", OwnDeleteCount: 60), approval);
        allOwn.Action.Should().Be(PolicyAction.Run);
        allOwn.RequiresRevitApproval.Should().BeFalse();

        PolicyDecision foreign = Decide(new WriteImpact(0, 0, 60, SensitiveDeletedKinds.None, "Delete 60.", OwnDeleteCount: 9), approval);
        foreign.Action.Should().Be(PolicyAction.Confirm);
        foreign.RequiresRevitApproval.Should().BeTrue();
    }

    [Fact]
    public void Views_sheets_and_families_the_session_created_are_free_too()
    {
        foreach (SensitiveDeletedKinds kind in new[] { SensitiveDeletedKinds.View, SensitiveDeletedKinds.Sheet, SensitiveDeletedKinds.Family })
        {
            PolicyDecision decision = Decide(new WriteImpact(0, 0, 3, kind, "Delete.", OwnDeleteCount: 3), ScopeAll);
            decision.Action.Should().Be(PolicyAction.Run, kind.ToString());
            decision.RequiresRevitApproval.Should().BeFalse(kind.ToString());
        }
    }

    [Fact]
    public void The_script_switch_still_refuses_a_script_that_deletes_only_own_elements()
    {
        var impact = new WriteImpact(0, 0, 3, SensitiveDeletedKinds.None, "s", OwnDeleteCount: 3);
        WritePolicy.Decide(RiskLevel.Script, impact, WriteThresholds.Default, confirm: true, scriptEnabled: false, approvalMode: NewDefaults)
            .Action.Should().Be(PolicyAction.Refuse);
    }

    [Fact]
    public void Authorization_is_reported_for_each_way_a_write_can_be_allowed()
    {
        // direct: nothing needed a confirmation (cards only above the limits).
        ApprovalModeSettings aboveLimits = NewDefaults with { DestructiveScope = ApprovalDestructiveScope.NeedsHuman };
        PolicyDecision direct = Decide(new WriteImpact(0, 0, 2, SensitiveDeletedKinds.None, "s"), aboveLimits);
        Authorization(direct, approvedInRevit: false, confirm: false).Should().Be(WriteAuthorization.Direct);
        Authorization(direct, approvedInRevit: false, confirm: true).Should().Be(WriteAuthorization.Direct, "confirm: true that nobody needed is not a confirmation");

        // direct: all own, and it would not have needed anything either.
        PolicyDecision ownSmall = Decide(new WriteImpact(0, 0, 2, SensitiveDeletedKinds.None, "s", OwnDeleteCount: 2), aboveLimits);
        Authorization(ownSmall, approvedInRevit: false, confirm: false).Should().Be(WriteAuthorization.Direct);

        // own_elements: it would have needed a human.
        PolicyDecision own = Decide(new WriteImpact(0, 0, 11, SensitiveDeletedKinds.Level, "s", OwnDeleteCount: 11), NewDefaults);
        Authorization(own, approvedInRevit: false, confirm: false).Should().Be(WriteAuthorization.OwnElements);

        // confirmed_in_chat: a reason to confirm and the call carried confirm: true.
        var needsHuman = new WriteImpact(0, 0, 11, SensitiveDeletedKinds.Level, "s");
        PolicyDecision confirmed = Decide(needsHuman, ApprovalModeSettings.Legacy, confirm: true);
        confirmed.Action.Should().Be(PolicyAction.Run);
        Authorization(confirmed, approvedInRevit: false, confirm: true).Should().Be(WriteAuthorization.ConfirmedInChat);

        // approved_in_revit: the card was approved.
        PolicyDecision approved = Decide(needsHuman, NewDefaults, approvedInRevit: true);
        approved.Action.Should().Be(PolicyAction.Run);
        Authorization(approved, approvedInRevit: true, confirm: false).Should().Be(WriteAuthorization.ApprovedInRevit);
        Authorization(approved, approvedInRevit: true, confirm: true).Should().Be(WriteAuthorization.ApprovedInRevit);
    }

    [Theory]
    [InlineData(null, WriteAuthorization.Direct)]
    [InlineData("direct", WriteAuthorization.Direct)]
    [InlineData("approved-revit", WriteAuthorization.ApprovedInRevit)]
    [InlineData("approved-script", WriteAuthorization.ApprovedInRevit)]
    [InlineData("trusted-script", WriteAuthorization.ApprovedInRevit)]
    [InlineData("confirmed", WriteAuthorization.ConfirmedInChat)]
    [InlineData("own-elements", WriteAuthorization.OwnElements)]
    public void An_audit_label_maps_to_one_authorization(string? label, string expected)
    {
        ApprovalDecisions.ToAuthorization(label).Should().Be(expected);
    }

    private static string Authorization(PolicyDecision decision, bool approvedInRevit, bool confirm) =>
        ApprovalDecisions.ToAuthorization(ApprovalDecisions.Of(decision, approvedInRevit, confirm));
}
