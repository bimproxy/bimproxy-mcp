// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Tests;

/// <summary>The language of the panel: English by default, a saved choice wins, the menu switches it at once and saves it.</summary>
public sealed class PanelLanguageTests
{
    [Fact]
    public void No_file_means_English_even_when_Windows_and_Revit_speak_French()
    {
        string state = NewState();
        StaThread.Run(() =>
        {
            CultureInfo previous = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            try
            {
                var vm = PanelFixture.Create(state, PrivacyLevel.Protected);
                File.Exists(Path.Combine(state, "ui.json")).Should().BeFalse();
                vm.LanguageCode.Should().Be("en");
                vm.SelectedLanguage.Name.Should().Be("English");
                vm.SettingsTitle.Should().Be("Settings");
                vm.NavStatus.Should().Be("Status");
            }
            finally
            {
                CultureInfo.CurrentUICulture = previous;
            }
        });
    }

    [Fact]
    public void An_old_file_without_a_language_means_English()
    {
        string state = NewState();
        _ = Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "ui.json"), "{ \"windowWidth\": 1100, \"windowHeight\": 700, \"isExpanded\": true, \"selectedPage\": \"Settings\", \"notificationsEnabled\": true }");
        StaThread.Run(() =>
        {
            CultureInfo previous = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            try
            {
                var vm = PanelFixture.Create(state, PrivacyLevel.Protected);
                vm.LanguageCode.Should().Be("en");
                vm.SettingsTitle.Should().Be("Settings");
                vm.Preferences.WindowWidth.Should().Be(1100, "the other preferences of the old file are kept");
            }
            finally
            {
                CultureInfo.CurrentUICulture = previous;
            }
        });
    }

    [Fact]
    public void A_saved_choice_wins()
    {
        string state = NewState();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, language: "fr");
            vm.LanguageCode.Should().Be("fr");
            vm.SelectedLanguage.Name.Should().Be("Français");
            vm.SettingsTitle.Should().Be("Réglages");
            vm.NavStatus.Should().Be("Statut");
        });
    }

    [Fact]
    public void The_menu_lists_each_language_in_its_own_language_without_flags()
    {
        string state = NewState();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected);
            vm.LanguageChoices.Select(c => c.Name).Should().Equal("English", "Français");
            vm.LanguageChoices.Select(c => c.Code).Should().Equal("en", "fr");
            vm.LanguagePickerAutomation.Should().Be("Language");
        });
    }

    [Fact]
    public void Choosing_a_language_applies_at_once_saves_it_and_keeps_the_other_preferences()
    {
        string state = NewState();
        var raised = new List<string>();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected);
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "<all>");
            vm.SettingsTitle.Should().Be("Settings");

            vm.SelectedLanguage = vm.LanguageChoices[1];

            vm.LanguageCode.Should().Be("fr");
            vm.SettingsTitle.Should().Be("Réglages");
            vm.SettingsApprovalEnabledLabel.Should().Be("Approuver dans Revit");
            vm.LanguagePickerAutomation.Should().Be("Langue");
            raised.Should().Contain(string.Empty, "an empty property name makes every binding read its text again");
            UiPreferences.Load(Path.Combine(state, "ui.json")).Language.Should().Be("fr");

            // Another preference saved later does not lose the language.
            vm.SelectedPage = ExpandedPage.Settings;
            UiPreferences.Load(Path.Combine(state, "ui.json")).Language.Should().Be("fr");
            UiPreferences.Load(Path.Combine(state, "ui.json")).SelectedPage.Should().Be(ExpandedPage.Settings);

            vm.SelectedLanguage = vm.LanguageChoices[0];
            vm.SettingsTitle.Should().Be("Settings");
            UiPreferences.Load(Path.Combine(state, "ui.json")).Language.Should().Be("en");
        });
    }

    [Fact]
    public void Choosing_the_language_already_shown_changes_nothing()
    {
        string state = NewState();
        var raised = new List<string>();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected);
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "<all>");
            vm.SelectedLanguage = vm.LanguageChoices[0];
            raised.Should().BeEmpty();
            File.Exists(Path.Combine(state, "ui.json")).Should().BeFalse();
        });
    }

    private static string NewState() =>
        Path.Combine(Path.GetTempPath(), "bimproxy-ui-tests", Guid.NewGuid().ToString("N"));
}
