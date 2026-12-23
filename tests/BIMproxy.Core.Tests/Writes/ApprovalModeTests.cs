// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class ApprovalModeTests
{
    [Fact]
    public void A_new_install_approves_destructive_changes_and_scripts_in_revit_not_ordinary_writes()
    {
        ApprovalModeSettings defaults = ApprovalModeSettings.Default;
        defaults.Should().Be(new ApprovalModeSettings(Enabled: true, Write: false, Destructive: true, Script: true, DestructiveScope: ApprovalDestructiveScope.All));
        defaults.RequiresApproval(RiskLevel.Read).Should().BeFalse();
        defaults.RequiresApproval(RiskLevel.View).Should().BeFalse();
        defaults.RequiresApproval(RiskLevel.Write).Should().BeFalse();
        defaults.RequiresApproval(RiskLevel.Destructive).Should().BeTrue();
        defaults.RequiresApproval(RiskLevel.Script).Should().BeTrue();
        ApprovalModeSettings.DefaultTimeout.Should().Be(TimeSpan.FromMinutes(2));
        ApprovalModeSettings.Legacy.Enabled.Should().BeFalse("an existing install keeps approval off unless the user turned it on");
    }

    [Fact]
    public void No_settings_file_gives_the_new_defaults()
    {
        string folder = NewFolder();
        BimproxySettings loaded = BimproxySettings.Load(Path.Combine(folder, "settings.json"), out string? warning);
        warning.Should().BeNull();
        loaded.EffectiveApprovalMode.Should().Be(ApprovalModeSettings.Default);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{ \"privacyLevel\": \"strict\", \"liveViewEnabled\": false }")]
    [InlineData("not json")]
    public void An_existing_settings_file_without_approval_keeps_it_off_on_upgrade(string content)
    {
        string folder = NewFolder();
        string path = Path.Combine(folder, "settings.json");
        File.WriteAllText(path, content);

        BimproxySettings.Load(path, out _).EffectiveApprovalMode.Should().Be(ApprovalModeSettings.Legacy);
        File.ReadAllText(path).Should().Be(content, "loading never rewrites the user's file");
    }

    [Fact]
    public void An_existing_settings_file_keeps_exactly_the_approval_it_holds()
    {
        string folder = NewFolder();
        string path = Path.Combine(folder, "settings.json");
        File.WriteAllText(path, "{ \"approvalMode\": { \"enabled\": true, \"write\": true, \"destructive\": false, \"script\": true } }");

        BimproxySettings.Load(path, out _).EffectiveApprovalMode.Should().Be(new ApprovalModeSettings(true, true, false, true, ApprovalDestructiveScope.All));
    }

    [Fact]
    public void A_file_without_a_destructive_scope_means_all_and_a_new_install_writes_its_scope()
    {
        string folder = NewFolder();
        string old = Path.Combine(folder, "old.json");
        File.WriteAllText(old, "{ \"approvalMode\": { \"enabled\": true, \"write\": false, \"destructive\": true, \"script\": true } }");
        BimproxySettings.Load(old, out _).EffectiveApprovalMode.DestructiveScope.Should().Be(ApprovalDestructiveScope.All);

        string fresh = Path.Combine(folder, "settings.json");
        var store = new BimproxySettingsStore(BimproxySettings.Default, fresh);
        store.UpdateLiveViewEnabled(false).Should().BeTrue();
        File.ReadAllText(fresh).Should().Contain("destructiveScope").And.Contain("\"all\"");
        BimproxySettings.Load(fresh, out _).EffectiveApprovalMode.Should().Be(ApprovalModeSettings.Default);
    }

    [Theory]
    [InlineData(ApprovalDestructiveScope.NeedsHuman, false)]
    [InlineData(ApprovalDestructiveScope.All, true)]
    public void Deleting_a_few_of_the_sessions_own_elements_needs_no_card_whatever_the_scope_and_says_why_only_when_it_would_have(ApprovalDestructiveScope scope, bool wouldHaveNeededTheCard)
    {
        var own = new WriteImpact(0, 0, 3, SensitiveDeletedKinds.None, "Delete 3 own walls.", OwnDeleteCount: 3);
        PolicyDecision decision = WritePolicy.Decide(RiskLevel.Destructive, own, WriteThresholds.Default, confirm: false, approvalMode: ApprovalModeSettings.Default with { Enabled = true, DestructiveScope = scope });
        decision.RequiresRevitApproval.Should().BeFalse();
        decision.Action.Should().Be(PolicyAction.Run);
        decision.OwnElementsOnly.Should().Be(wouldHaveNeededTheCard);
    }

    [Theory]
    [InlineData(RiskLevel.Destructive, 1, 0)]
    [InlineData(RiskLevel.Destructive, 3, 2)]
    [InlineData(RiskLevel.Write, 1, 0)]
    public void On_a_new_install_deleting_one_existing_element_waits_for_the_revit_card_whatever_the_declared_risk(RiskLevel declared, int deleted, int own)
    {
        var impact = new WriteImpact(0, 0, deleted, SensitiveDeletedKinds.None, "Delete walls.", OwnDeleteCount: own);

        PolicyDecision asked = WritePolicy.Decide(declared, impact, WriteThresholds.Default, confirm: true, approvalMode: ApprovalModeSettings.Default);
        asked.Action.Should().Be(PolicyAction.Confirm, "confirm: true from the AI does not replace the card");
        asked.RequiresRevitApproval.Should().BeTrue();
        asked.Reason.Should().Contain("did not create");

        WritePolicy.Decide(declared, impact, WriteThresholds.Default, confirm: false, approvalMode: ApprovalModeSettings.Default, approvedInRevit: true)
            .Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void Earlier_deletions_never_make_a_change_that_deletes_nothing_ask()
    {
        // 3 deletions by earlier calls of the window are in the count; this call only modifies.
        var change = new WriteImpact(0, 1, 3, SensitiveDeletedKinds.None, "Move 1 wall.");
        WritePolicy.Decide(RiskLevel.Write, change, WriteThresholds.Default, confirm: false, approvalMode: ApprovalModeSettings.Default, deletedByThisCall: 0)
            .Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void With_the_scope_above_the_limits_deleting_one_existing_element_runs_without_a_card()
    {
        var one = new WriteImpact(0, 0, 1, SensitiveDeletedKinds.None, "Delete 1 wall.");
        ApprovalModeSettings limits = ApprovalModeSettings.Default with { DestructiveScope = ApprovalDestructiveScope.NeedsHuman };
        WritePolicy.Decide(RiskLevel.Destructive, one, WriteThresholds.Default, confirm: false, approvalMode: limits)
            .Action.Should().Be(PolicyAction.Run);
    }

    [Theory]
    [InlineData(ApprovalDestructiveScope.NeedsHuman)]
    [InlineData(ApprovalDestructiveScope.All)]
    public void Above_the_threshold_a_level_and_the_purge_always_need_the_card(ApprovalDestructiveScope scope)
    {
        ApprovalModeSettings approval = ApprovalModeSettings.Default with { Enabled = true, DestructiveScope = scope };
        var many = new WriteImpact(0, 0, 51, SensitiveDeletedKinds.None, "Delete 51 walls.");
        var level = new WriteImpact(0, 0, 1, SensitiveDeletedKinds.Level, "Delete 1 level.");
        var purge = new WriteImpact(0, 0, 4, SensitiveDeletedKinds.None, "Purge 4 unused elements.", AlwaysConfirm: true);
        foreach (WriteImpact impact in new[] { many, level, purge })
        {
            PolicyDecision decision = WritePolicy.Decide(RiskLevel.Destructive, impact, WriteThresholds.Default, confirm: true, approvalMode: approval);
            decision.RequiresRevitApproval.Should().BeTrue(impact.Summary);
            decision.Action.Should().Be(PolicyAction.Confirm, "confirm: true from the AI does not replace the card: " + impact.Summary);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void With_the_new_defaults_what_needs_a_human_goes_to_the_revit_card_even_when_declared_as_a_write(bool alwaysConfirm, bool deletesALevel, bool overThreshold)
    {
        var impact = new WriteImpact(
            0,
            overThreshold ? 501 : 1,
            deletesALevel ? 1 : 0,
            deletesALevel ? SensitiveDeletedKinds.Level : SensitiveDeletedKinds.None,
            "change",
            AlwaysConfirm: alwaysConfirm);

        PolicyDecision decision = WritePolicy.Decide(RiskLevel.Write, impact, WriteThresholds.Default, confirm: true, approvalMode: ApprovalModeSettings.Default with { Enabled = true });

        decision.Action.Should().Be(PolicyAction.Confirm, "confirm: true from the AI does not replace the card");
        decision.RequiresRevitApproval.Should().BeTrue();
    }

    [Fact]
    public void With_the_new_defaults_an_ordinary_write_and_the_sessions_own_elements_run_without_a_card()
    {
        var small = new WriteImpact(1, 2, 0, SensitiveDeletedKinds.None, "Create 1 wall.");
        WritePolicy.Decide(RiskLevel.Write, small, WriteThresholds.Default, confirm: false, approvalMode: ApprovalModeSettings.Default with { Enabled = true })
            .Action.Should().Be(PolicyAction.Run);

        // 60 deletions, all of elements this session created: not counted against the threshold of 50.
        var own = new WriteImpact(0, 0, 60, SensitiveDeletedKinds.None, "Delete 60 own walls.", OwnDeleteCount: 60);
        PolicyDecision ownDecision = WritePolicy.Decide(RiskLevel.Destructive, own, WriteThresholds.Default, confirm: false, approvalMode: ApprovalModeSettings.Default with { Enabled = true, Destructive = false });
        ownDecision.Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void Approval_on_for_writes_only_still_sends_an_always_confirm_write_to_the_card()
    {
        var writesOnly = new ApprovalModeSettings(Enabled: true, Write: true, Destructive: false, Script: false);
        var impact = new WriteImpact(0, 1, 0, SensitiveDeletedKinds.None, "Save.", AlwaysConfirm: true);
        WritePolicy.Decide(RiskLevel.Write, impact, WriteThresholds.Default, confirm: true, approvalMode: writesOnly)
            .RequiresRevitApproval.Should().BeTrue("no setting may route less to the card than before");
    }

    private static string NewFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bimproxy-approval-defaults-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Fact]
    public void Approval_mode_settings_persist_and_reload_through_settings_json()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bimproxy-approval-settings-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(tempDir, "settings.json");
        try
        {
            var store = new BimproxySettingsStore(BimproxySettings.ExistingFileDefaults, path);
            store.Current.EffectiveApprovalMode.Enabled.Should().BeFalse();

            var custom = new ApprovalModeSettings(Enabled: true, Write: false, Destructive: true, Script: true);
            store.UpdateApprovalMode(custom).Should().BeTrue();

            BimproxySettings reloaded = BimproxySettings.Load(path, out string? warning);
            warning.Should().BeNull();
            reloaded.EffectiveApprovalMode.Enabled.Should().BeTrue();
            reloaded.EffectiveApprovalMode.Write.Should().BeFalse();
            reloaded.EffectiveApprovalMode.Destructive.Should().BeTrue();
            reloaded.EffectiveApprovalMode.Script.Should().BeTrue();
            reloaded.EffectiveApprovalMode.RequiresApproval(RiskLevel.Write).Should().BeFalse();
            reloaded.EffectiveApprovalMode.RequiresApproval(RiskLevel.Destructive).Should().BeTrue();
            reloaded.EffectiveApprovalMode.RequiresApproval(RiskLevel.Script).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Write_policy_hook_requires_revit_approval_only_for_selected_risk_levels_and_upgrades()
    {
        // The scope of settings written before 0.4.0: every destructive call goes to the card.
        var destructiveOnly = new ApprovalModeSettings(Enabled: true, Write: false, Destructive: true, Script: false, DestructiveScope: ApprovalDestructiveScope.All);

        var smallWrite = new WriteImpact(1, 2, 0, SensitiveDeletedKinds.None, "Create 1 wall.");
        PolicyDecision writeDecision = WritePolicy.Decide(
            RiskLevel.Write,
            smallWrite,
            WriteThresholds.Default,
            confirm: false,
            approvalMode: destructiveOnly);
        writeDecision.Action.Should().Be(PolicyAction.Run);
        writeDecision.RequiresRevitApproval.Should().BeFalse();

        // Modifying > 500 elements upgrades Write to Destructive, which triggers Revit approval mode.
        var massModify = new WriteImpact(0, 501, 0, SensitiveDeletedKinds.None, "Modify 501 walls.");
        PolicyDecision upgraded = WritePolicy.Decide(
            RiskLevel.Write,
            massModify,
            WriteThresholds.Default,
            confirm: false,
            approvalMode: destructiveOnly);
        upgraded.Action.Should().Be(PolicyAction.Confirm);
        upgraded.EffectiveRisk.Should().Be(RiskLevel.Destructive);
        upgraded.RequiresRevitApproval.Should().BeTrue();

        // Small destructive call below deletion threshold still requires Revit approval when Destructive is enabled.
        var smallDelete = new WriteImpact(0, 0, 2, SensitiveDeletedKinds.None, "Delete 2 walls.");
        PolicyDecision destructiveDecision = WritePolicy.Decide(
            RiskLevel.Destructive,
            smallDelete,
            WriteThresholds.Default,
            confirm: false,
            approvalMode: destructiveOnly);
        destructiveDecision.Action.Should().Be(PolicyAction.Confirm);
        destructiveDecision.RequiresRevitApproval.Should().BeTrue();
        destructiveDecision.Reversible.Should().BeFalse();
    }

    [Fact]
    public void Confirm_true_from_ai_cannot_bypass_approve_in_revit_mode()
    {
        var writeMode = new ApprovalModeSettings(Enabled: true, Write: true, Destructive: true, Script: true);
        var impact = new WriteImpact(1, 0, 0, SensitiveDeletedKinds.None, "Create 1 level.");

        // AI sends confirm: true without window approval -> still requires Revit approval.
        PolicyDecision spoofed = WritePolicy.Decide(
            RiskLevel.Write,
            impact,
            WriteThresholds.Default,
            confirm: true,
            approvalMode: writeMode,
            approvedInRevit: false);
        spoofed.Action.Should().Be(PolicyAction.Confirm);
        spoofed.RequiresRevitApproval.Should().BeTrue();

        // After user approves in the BIMproxy window -> runs directly (even if a threshold was also crossed).
        var levelDelete = new WriteImpact(0, 0, 1, SensitiveDeletedKinds.Level, "Delete 1 level.", AlwaysConfirm: true);
        PolicyDecision approved = WritePolicy.Decide(
            RiskLevel.Destructive,
            levelDelete,
            WriteThresholds.Default,
            confirm: false,
            approvalMode: writeMode,
            approvedInRevit: true);
        approved.Action.Should().Be(PolicyAction.Run);
        approved.RequiresRevitApproval.Should().BeTrue();
    }

    [Fact]
    public void Script_disabled_is_still_refused_even_when_approval_mode_is_enabled()
    {
        var allEnabled = new ApprovalModeSettings(Enabled: true, Write: true, Destructive: true, Script: true);
        var impact = new WriteImpact(0, 1, 0, SensitiveDeletedKinds.None, "Run script.");

        PolicyDecision refused = WritePolicy.Decide(
            RiskLevel.Script,
            impact,
            WriteThresholds.Default,
            confirm: true,
            scriptEnabled: false,
            approvalMode: allEnabled,
            approvedInRevit: true);
        refused.Action.Should().Be(PolicyAction.Refuse);

        PolicyDecision needsApproval = WritePolicy.Decide(
            RiskLevel.Script,
            impact,
            WriteThresholds.Default,
            confirm: false,
            scriptEnabled: true,
            approvalMode: allEnabled,
            approvedInRevit: false);
        needsApproval.Action.Should().Be(PolicyAction.Confirm);
        needsApproval.RequiresRevitApproval.Should().BeTrue();
    }

    [Fact]
    public void State_machine_approve_issues_single_use_grant_matching_call_and_tool()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var machine = new ApprovalStateMachine(() => now);
        var resolutions = new List<ApprovalResolution>();
        machine.Resolved += (_, r) => resolutions.Add(r);

        var pending = MakePending("appr-1", "call-1", "create_wall", now, now + ApprovalModeSettings.DefaultTimeout);
        machine.Submit(pending);

        machine.PendingCount.Should().Be(1);
        machine.ActiveApproval.Should().Be(pending);
        machine.RemainingTime.Should().Be(TimeSpan.FromMinutes(2));

        ApprovalResolution? resolution = machine.Decide("appr-1", approved: true);
        resolution.Should().NotBeNull();
        resolution!.Status.Should().Be(ApprovalStatus.Approved);
        resolution.Approved.Should().BeTrue();
        machine.PendingCount.Should().Be(0);
        machine.ActiveApproval.Should().BeNull();
        resolutions.Should().ContainSingle().Which.Status.Should().Be(ApprovalStatus.Approved);

        // Wrong tool or wrong call id cannot consume the grant.
        machine.TryConsumeGrant("call-1", "delete_elements").Should().BeFalse();
        machine.TryConsumeGrant("call-other", "create_wall").Should().BeFalse();

        // Exact (callId, tool) consumes once and cannot be reused.
        machine.TryConsumeGrant("call-1", "create_wall").Should().BeTrue();
        machine.TryConsumeGrant("call-1", "create_wall").Should().BeFalse();

        // Second decision on an already resolved approval is ignored.
        machine.Decide("appr-1", approved: false).Should().BeNull();
    }

    [Fact]
    public void Closing_the_server_connection_cancels_only_its_pending_approvals()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var machine = new ApprovalStateMachine(() => now);

        machine.Submit(MakePending("appr-a", "call-a", "create_level", now, now + TimeSpan.FromMinutes(2)) with { OriginConnectionId = "conn-1" });
        machine.Submit(MakePending("appr-b", "call-b", "create_wall", now, now + TimeSpan.FromMinutes(2)) with { OriginConnectionId = "conn-2" });

        machine.CancelFromConnection("conn-1").Should().Be(1);

        machine.PendingCount.Should().Be(1);
        machine.SnapshotPending().Should().ContainSingle().Which.ApprovalId.Should().Be("appr-b");
        machine.TryConsumeGrant("call-a", "create_level").Should().BeFalse();
    }

    [Fact]
    public void State_machine_refuse_clears_pending_and_never_issues_grant()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var machine = new ApprovalStateMachine(() => now);

        machine.Submit(MakePending("appr-2", "call-2", "delete_elements", now, now + TimeSpan.FromMinutes(2)));
        ApprovalResolution? resolution = machine.Decide("appr-2", approved: false);

        resolution.Should().NotBeNull();
        resolution!.Status.Should().Be(ApprovalStatus.Refused);
        resolution.Approved.Should().BeFalse();
        machine.PendingCount.Should().Be(0);
        machine.TryConsumeGrant("call-2", "delete_elements").Should().BeFalse();
    }

    [Fact]
    public void State_machine_expires_pending_after_two_minutes_and_rejects_late_approve()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var machine = new ApprovalStateMachine(() => now);
        var resolved = new List<ApprovalResolution>();
        machine.Resolved += (_, r) => resolved.Add(r);

        machine.Submit(MakePending("appr-timeout", "call-timeout", "execute_batch", now, now + TimeSpan.FromMinutes(2)));

        now = now.AddSeconds(119);
        machine.PendingCount.Should().Be(1);
        machine.RemainingTime.Should().Be(TimeSpan.FromSeconds(1));

        now = now.AddSeconds(2);
        IReadOnlyList<ApprovalResolution> expired = machine.ExpireDue();
        expired.Should().ContainSingle();
        expired[0].ApprovalId.Should().Be("appr-timeout");
        expired[0].Status.Should().Be(ApprovalStatus.TimedOut);
        expired[0].Approved.Should().BeFalse();
        machine.PendingCount.Should().Be(0);
        machine.ActiveApproval.Should().BeNull();
        resolved.Should().ContainSingle().Which.Status.Should().Be(ApprovalStatus.TimedOut);

        // Late approve click after timeout returns null and never grants execution.
        machine.Decide("appr-timeout", approved: true).Should().BeNull();
        machine.TryConsumeGrant("call-timeout", "execute_batch").Should().BeFalse();
    }

    [Fact]
    public void State_machine_cancel_dismisses_pending_and_maintains_fifo_order()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var machine = new ApprovalStateMachine(() => now);

        PendingApproval first = MakePending("appr-a", "call-a", "create_level", now, now + TimeSpan.FromMinutes(2));
        PendingApproval second = MakePending("appr-b", "call-b", "create_wall", now, now + TimeSpan.FromMinutes(2));
        machine.Submit(first);
        machine.Submit(second);

        machine.PendingCount.Should().Be(2);
        machine.ActiveApproval.Should().Be(first);

        ApprovalResolution? cancelled = machine.Cancel("appr-a", timedOut: false);
        cancelled.Should().NotBeNull();
        cancelled!.Status.Should().Be(ApprovalStatus.Cancelled);
        machine.PendingCount.Should().Be(1);
        machine.ActiveApproval.Should().Be(second);
    }

    private static PendingApproval MakePending(
        string approvalId,
        string callId,
        string tool,
        DateTimeOffset requestedAt,
        DateTimeOffset expiresAt) =>
        new(
            approvalId,
            callId,
            tool,
            "Test write summary.",
            CreateCount: 1,
            ModifyCount: 0,
            DeleteCount: 0,
            Reversible: true,
            EffectiveRisk: "write",
            Reason: "Approve in Revit mode is enabled for Write operations.",
            RequestedAtUtc: requestedAt,
            ExpiresAtUtc: expiresAt);
}
