// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.UI.Tests;

/// <summary>The scope choice of the deletion card: the description follows it, and choosing it keeps the other switches.</summary>
public sealed class ApprovalScopeViewModelTests
{
    private const string NeedsHumanText = "And always for views, sheets, levels, families and purge. The AI's own work excluded.";
    private const string AllText = "Every deletion and every large change waits for your click.";

    [Fact]
    public void The_description_follows_the_scope()
    {
        var seen = new List<string>();
        WithEnglish(state =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true);
            vm.PropertyChanged += (_, e) => seen.Add(e.PropertyName ?? string.Empty);

            vm.ApprovalDestructiveScopeIndex.Should().Be(0);
            vm.SettingsApprovalDestructiveDescription.Should().Be(NeedsHumanText);

            vm.ApprovalDestructiveScopeIndex = 1;
            vm.SettingsApprovalDestructiveDescription.Should().Be(AllText);

            vm.ApprovalDestructiveScopeIndex = 0;
            vm.SettingsApprovalDestructiveDescription.Should().Be(NeedsHumanText);
        });

        seen.Should().Contain("SettingsApprovalDestructiveDescription");
        seen.Should().Contain("ApprovalDestructiveScopeIndex");
    }

    [Theory]
    [InlineData(1, ApprovalDestructiveScope.All)]
    [InlineData(0, ApprovalDestructiveScope.NeedsHuman)]
    public void Choosing_the_scope_persists_it_and_keeps_the_switches(int index, ApprovalDestructiveScope expected)
    {
        WithEnglish(state =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true);
            vm.ApprovalModeWrite = false;
            vm.ApprovalModeScript = false;

            // Start from the other value so that the choice is a real change.
            vm.ApprovalDestructiveScopeIndex = index == 1 ? 0 : 1;
            vm.ApprovalDestructiveScopeIndex = index;

            ApprovalModeSettings saved = BimproxySettings.Load(Path.Combine(state, "settings.json"), out _).EffectiveApprovalMode;
            saved.DestructiveScope.Should().Be(expected);
            saved.Enabled.Should().BeTrue();
            saved.Write.Should().BeFalse();
            saved.Destructive.Should().BeTrue();
            saved.Script.Should().BeFalse();
        });
    }

    [Fact]
    public void Another_switch_keeps_the_chosen_scope()
    {
        WithEnglish(state =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true);
            vm.ApprovalDestructiveScopeIndex = 1;
            vm.ApprovalModeScript = false;

            BimproxySettings.Load(Path.Combine(state, "settings.json"), out _).EffectiveApprovalMode.DestructiveScope
                .Should().Be(ApprovalDestructiveScope.All);
        });
    }

    [Fact]
    public void The_two_choices_and_their_descriptions_are_named_in_both_languages()
    {
        string state = Path.Combine(Path.GetTempPath(), "bimproxy-ui-tests", Guid.NewGuid().ToString("N"));
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true, language: "fr");
            vm.SettingsApprovalScopeNeedsHuman.Should().Be("Au-delà des limites");
            vm.SettingsApprovalScopeAll.Should().Be("À chaque suppression");
            vm.SettingsApprovalDestructiveLabel.Should().Be("Suppressions et gros changements");
            vm.SettingsApprovalDestructiveDescription.Should().StartWith("Et toujours pour vues, feuilles, niveaux, familles et purge.");
            vm.ApprovalDestructiveScopeIndex = 1;
            vm.SettingsApprovalDestructiveDescription.Should().Be("Chaque suppression et chaque gros changement attend votre clic.");

            vm.SelectedLanguage = vm.LanguageChoices[0];
            vm.SettingsApprovalScopeNeedsHuman.Should().Be("Above the limits");
            vm.SettingsApprovalScopeAll.Should().Be("Every deletion");
            vm.SettingsApprovalDestructiveDescription.Should().Be(AllText);
        });
    }

    private static void WithEnglish(Action<string> body)
    {
        string state = Path.Combine(Path.GetTempPath(), "bimproxy-ui-tests", Guid.NewGuid().ToString("N"));
        StaThread.Run(() => body(state));
    }
}
