// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class WritePolicyTests
{
    [Fact]
    public void The_default_limits_are_20_deletions_and_200_changes_in_10_minutes() =>
        WriteThresholds.Default.Should().Be(new WriteThresholds(20, 200, 10));

    [Fact]
    public void Small_write_or_deletion_below_threshold_runs_directly()
    {
        var writeImpact = new WriteImpact(2, 10, 0, SensitiveDeletedKinds.None, "Create 2, modify 10.");
        PolicyDecision writeDecision = WritePolicy.Decide(RiskLevel.Write, writeImpact, new WriteThresholds(50, 500), confirm: false);

        writeDecision.Action.Should().Be(PolicyAction.Run);
        writeDecision.EffectiveRisk.Should().Be(RiskLevel.Write);
        writeDecision.Reversible.Should().BeTrue();
        writeDecision.Reason.Should().BeNull();

        var smallDelete = new WriteImpact(0, 0, 50, SensitiveDeletedKinds.None, "Delete 50 walls.");
        PolicyDecision deleteDecision = WritePolicy.Decide(RiskLevel.Destructive, smallDelete, new WriteThresholds(50, 500), confirm: false);

        deleteDecision.Action.Should().Be(PolicyAction.Run);
        deleteDecision.EffectiveRisk.Should().Be(RiskLevel.Destructive);
        deleteDecision.Reversible.Should().BeFalse();
    }

    [Fact]
    public void Deleting_above_threshold_requires_confirmation_and_runs_with_confirm()
    {
        var impact = new WriteImpact(0, 0, 51, SensitiveDeletedKinds.None, "Delete 51 walls.");

        PolicyDecision unconfirmed = WritePolicy.Decide(RiskLevel.Destructive, impact, new WriteThresholds(50, 500), confirm: false);
        unconfirmed.Action.Should().Be(PolicyAction.Confirm);
        unconfirmed.Reversible.Should().BeFalse();
        unconfirmed.Reason.Should().Contain("51").And.Contain("50");

        PolicyDecision confirmed = WritePolicy.Decide(RiskLevel.Destructive, impact, new WriteThresholds(50, 500), confirm: true);
        confirmed.Action.Should().Be(PolicyAction.Run);
        confirmed.Reversible.Should().BeFalse();
    }

    [Theory]
    [InlineData(SensitiveDeletedKinds.View)]
    [InlineData(SensitiveDeletedKinds.Sheet)]
    [InlineData(SensitiveDeletedKinds.Level)]
    [InlineData(SensitiveDeletedKinds.Family)]
    public void Deleting_any_sensitive_kind_requires_confirmation_even_for_one_element(SensitiveDeletedKinds kind)
    {
        var impact = new WriteImpact(0, 0, 1, kind, "Delete 1 sensitive element.");

        PolicyDecision unconfirmed = WritePolicy.Decide(RiskLevel.Destructive, impact, new WriteThresholds(50, 500), confirm: false);
        unconfirmed.Action.Should().Be(PolicyAction.Confirm);
        unconfirmed.Reversible.Should().BeFalse();

        PolicyDecision confirmed = WritePolicy.Decide(RiskLevel.Destructive, impact, new WriteThresholds(50, 500), confirm: true);
        confirmed.Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void Always_confirm_operation_requires_confirmation_regardless_of_counts()
    {
        var impact = new WriteImpact(0, 0, 0, SensitiveDeletedKinds.None, "Synchronize with central.", AlwaysConfirm: true);

        WritePolicy.Decide(RiskLevel.Write, impact, new WriteThresholds(50, 500), confirm: false).Action.Should().Be(PolicyAction.Confirm);
        WritePolicy.Decide(RiskLevel.Write, impact, new WriteThresholds(50, 500), confirm: true).Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void Modifying_above_threshold_upgrades_risk_to_destructive_and_requires_confirmation()
    {
        var impact = new WriteImpact(0, 501, 0, SensitiveDeletedKinds.None, "Modify 501 walls.");

        PolicyDecision unconfirmed = WritePolicy.Decide(RiskLevel.Write, impact, new WriteThresholds(50, 500), confirm: false);
        unconfirmed.Action.Should().Be(PolicyAction.Confirm);
        unconfirmed.EffectiveRisk.Should().Be(RiskLevel.Destructive);
        unconfirmed.Reversible.Should().BeTrue();

        PolicyDecision confirmed = WritePolicy.Decide(RiskLevel.Write, impact, new WriteThresholds(50, 500), confirm: true);
        confirmed.Action.Should().Be(PolicyAction.Run);
        confirmed.EffectiveRisk.Should().Be(RiskLevel.Destructive);
    }

    [Fact]
    public void Confirm_true_never_overrides_refuse()
    {
        var impact = new WriteImpact(0, 1, 0, SensitiveDeletedKinds.None, "Run script.");

        PolicyDecision refused = WritePolicy.Decide(RiskLevel.Script, impact, new WriteThresholds(50, 500), confirm: true, scriptEnabled: false);
        refused.Action.Should().Be(PolicyAction.Refuse);
        refused.EffectiveRisk.Should().Be(RiskLevel.Script);

        PolicyDecision allowed = WritePolicy.Decide(RiskLevel.Script, impact, new WriteThresholds(50, 500), confirm: false, scriptEnabled: true);
        allowed.Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void Thresholds_validate_positive_integers_and_persist_in_settings()
    {
        WriteThresholds.TryCreate(0, 100, out _).Should().BeFalse();
        WriteThresholds.TryCreate(10, -5, out _).Should().BeFalse();
        WriteThresholds.TryCreate(25, 250, out WriteThresholds? valid).Should().BeTrue();
        valid!.MaxDeleteWithoutConfirm.Should().Be(25);
        valid.MaxModifyWithoutConfirm.Should().Be(250);

        string tempDir = Path.Combine(Path.GetTempPath(), "bimproxy-settings-test-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(tempDir, "settings.json");
        try
        {
            var store = new BimproxySettingsStore(new BimproxySettings(PrivacyLevel.Strict), path);
            store.UpdateThresholds(valid).Should().BeTrue();

            BimproxySettings reloaded = BimproxySettings.Load(path, out string? warning);
            warning.Should().BeNull();
            reloaded.PrivacyLevel.Should().Be(PrivacyLevel.Strict);
            reloaded.EffectiveThresholds.MaxDeleteWithoutConfirm.Should().Be(25);
            reloaded.EffectiveThresholds.MaxModifyWithoutConfirm.Should().Be(250);

            BimproxySettings bad = BimproxySettings.Parse("{\"thresholds\":{\"maxDeleteWithoutConfirm\":0,\"maxModifyWithoutConfirm\":10}}", out string? badWarning);
            badWarning.Should().NotBeNull();
            bad.EffectiveThresholds.Should().Be(WriteThresholds.Default);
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
    public void A_type_outside_the_charter_asks_for_confirmation_and_names_it()
    {
        var impact = new WriteImpact(1, 0, 0, SensitiveDeletedKinds.None, "Duplicate one type.", OffCharterTypeName: "My Wall");

        PolicyDecision decision = WritePolicy.Decide(RiskLevel.Write, impact, WriteThresholds.Default, confirm: false);

        decision.Action.Should().Be(PolicyAction.Confirm);
        decision.Reason.Should().Contain("'My Wall'").And.Contain("practice charter");
        decision.Reversible.Should().BeTrue();
    }

    [Fact]
    public void Confirm_true_lets_an_off_charter_type_through()
    {
        var impact = new WriteImpact(1, 0, 0, SensitiveDeletedKinds.None, "Duplicate one type.", OffCharterTypeName: "My Wall");

        WritePolicy.Decide(RiskLevel.Write, impact, WriteThresholds.Default, confirm: true).Action.Should().Be(PolicyAction.Run);
    }

    [Fact]
    public void No_off_charter_name_changes_nothing()
    {
        var impact = new WriteImpact(1, 0, 0, SensitiveDeletedKinds.None, "Duplicate one type.");

        WritePolicy.Decide(RiskLevel.Write, impact, WriteThresholds.Default, confirm: false).Action.Should().Be(PolicyAction.Run);
    }
}
