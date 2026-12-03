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
    public void Default_approval_mode_is_off_and_requires_no_approval_for_any_risk()
    {
        ApprovalModeSettings defaults = ApprovalModeSettings.Default;
        defaults.Enabled.Should().BeFalse();
        defaults.RequiresApproval(RiskLevel.Read).Should().BeFalse();
        defaults.RequiresApproval(RiskLevel.View).Should().BeFalse();
        defaults.RequiresApproval(RiskLevel.Write).Should().BeFalse();
        defaults.RequiresApproval(RiskLevel.Destructive).Should().BeFalse();
        defaults.RequiresApproval(RiskLevel.Script).Should().BeFalse();
        ApprovalModeSettings.DefaultTimeout.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void Approval_mode_settings_persist_and_reload_through_settings_json()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bimproxy-approval-settings-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(tempDir, "settings.json");
        try
        {
            var store = new BimproxySettingsStore(BimproxySettings.Default, path);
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
        var destructiveOnly = new ApprovalModeSettings(Enabled: true, Write: false, Destructive: true, Script: false);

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
