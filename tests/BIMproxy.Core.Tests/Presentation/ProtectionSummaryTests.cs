// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>Rules of the protections shown on the Status page and in the menu.</summary>
public sealed class ProtectionSummaryTests
{
    [Theory]
    [InlineData(PrivacyLevel.Protected, "Privacy_Protected")]
    [InlineData(PrivacyLevel.Strict, "Privacy_Strict")]
    [InlineData(PrivacyLevel.Open, "Privacy_Open")]
    public void The_privacy_level_in_use_is_named(PrivacyLevel level, string key)
    {
        ProtectionSummary.From(level, approvalOn: false, ExpertMode.Off).PrivacyLabelKey.Should().Be(key);
    }

    [Theory]
    [InlineData(PrivacyLevel.Protected, UiTone.Ok)]
    [InlineData(PrivacyLevel.Strict, UiTone.Ok)]
    [InlineData(PrivacyLevel.Open, UiTone.Warn)]
    public void Only_the_open_level_is_a_warning_and_never_an_error(PrivacyLevel level, UiTone tone)
    {
        ProtectionSummary.From(level, approvalOn: false, ExpertMode.Off).PrivacyTone.Should().Be(tone, "Open is a choice of the user, not a failure");
    }

    [Theory]
    [InlineData(true, "Status_ApprovalOn")]
    [InlineData(false, "Status_ApprovalOff")]
    public void The_approval_mode_reads_on_or_off(bool approvalOn, string key)
    {
        ProtectionSummary.From(PrivacyLevel.Protected, approvalOn, ExpertMode.Off).ApprovalValueKey.Should().Be(key);
    }

    [Fact]
    public void The_expert_mode_row_is_hidden_while_scripts_are_off()
    {
        ProtectionSummary summary = ProtectionSummary.From(PrivacyLevel.Protected, approvalOn: true, ExpertMode.Off);

        summary.ShowExpert.Should().BeFalse("the default installation shows nothing about scripts");
        summary.ExpertTone.Should().Be(UiTone.Neutral);
    }

    [Theory]
    [InlineData(ExpertMode.AskEachTime, "Settings_ExpertModeAsk")]
    [InlineData(ExpertMode.TrustUntilRevitCloses, "Status_ExpertTrust")]
    public void Scripts_that_are_on_always_show_as_a_warning(ExpertMode mode, string key)
    {
        ProtectionSummary summary = ProtectionSummary.From(PrivacyLevel.Protected, approvalOn: false, mode);

        summary.ShowExpert.Should().BeTrue();
        summary.ExpertValueKey.Should().Be(key);
        summary.ExpertTone.Should().Be(UiTone.Warn);
    }

    [Fact]
    public void The_privacy_level_shows_a_shield()
    {
        ProtectionSummary.PrivacyIconKey.Should().Be("Icon.Shield");
    }
}
