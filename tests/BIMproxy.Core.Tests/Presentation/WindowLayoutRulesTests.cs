// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>
/// Rules of the BIMproxy window and of the menu: three pages, Status first, one AI connection switch, and no text
/// left behind by the pages that are gone. See docs/contributing/ui-design.md §3.
/// </summary>
public sealed class WindowLayoutRulesTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Fact]
    public void The_window_has_three_pages()
    {
        Enum.GetNames<ExpandedPage>().Should().Equal("Status", "History", "Reports", "Settings");
    }

    [Fact]
    public void The_window_opens_on_status_by_default()
    {
        UiPreferences.Default.SelectedPage.Should().Be(ExpandedPage.Status);
        UiPreferences.Parse("{}").SelectedPage.Should().Be(ExpandedPage.Status);
    }

    [Theory]
    [InlineData("activity")]
    [InlineData("Activity")]
    [InlineData("approvals")]
    [InlineData("Approvals")]
    [InlineData("somethingElse")]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("4")]
    [InlineData("-1")]
    public void A_preferences_file_that_names_a_page_that_is_gone_opens_status(string page)
    {
        UiPreferences loaded = UiPreferences.Parse("{\"windowWidth\": 1100, \"selectedPage\": \"" + page + "\"}");

        loaded.SelectedPage.Should().Be(ExpandedPage.Status);
        loaded.WindowWidth.Should().Be(1100, "the rest of the file still loads");
    }

    [Theory]
    [InlineData("status", ExpandedPage.Status)]
    [InlineData("History", ExpandedPage.History)]
    [InlineData("settings", ExpandedPage.Settings)]
    public void A_preferences_file_keeps_a_page_that_still_exists(string page, ExpandedPage expected)
    {
        UiPreferences.Parse("{\"selectedPage\": \"" + page + "\"}").SelectedPage.Should().Be(expected);
    }

    [Fact]
    public void The_former_notifications_switch_still_loads_and_is_written_back()
    {
        // The switch left the Settings page (confirmations are always shown); the value stays in the file so an
        // older BIMproxy that reads the same file keeps the choice of its user.
        UiPreferences loaded = UiPreferences.Parse("{\"notificationsEnabled\": false}");

        loaded.NotificationsEnabled.Should().BeFalse();
        UiPreferences.Parse(loaded.ToJson()).NotificationsEnabled.Should().BeFalse();
    }

    [Fact]
    public void The_rail_shows_the_four_pages_in_order()
    {
        string[] bindings = XDocument.Load(View("Views", "ExpandedView.xaml"))
            .Descendants(Presentation + "RadioButton")
            .Where(e => ((string?)e.Attribute("Style") ?? string.Empty).Contains("Bn.NavItem}", StringComparison.Ordinal))
            .Select(e => (string?)e.Attribute("IsChecked") ?? string.Empty)
            .ToArray();

        bindings.Should().HaveCount(4);
        bindings[0].Should().Contain("IsStatusPage");
        bindings[1].Should().Contain("IsHistoryPage");
        bindings[2].Should().Contain("IsReportsPage");
        bindings[3].Should().Contain("IsSettingsPage");
    }

    [Fact]
    public void The_window_has_one_ai_connection_switch()
    {
        // The switch is in the rail, visible from every page; no page repeats it.
        int switches = new[] { "ExpandedView.xaml", "StatusPage.xaml", "SettingsPage.xaml", "PrivacySettingsSection.xaml", "ExpertSettingsSection.xaml" }
            .Sum(file => File.ReadAllText(View("Views", file)).Split(new[] { "{Binding IsAccessEnabled" }, StringSplitOptions.None).Length - 1);

        switches.Should().Be(1);
    }

    [Fact]
    public void The_window_shows_confirmations_itself()
    {
        File.ReadAllText(View("Views", "ExpandedView.xaml")).Should().Contain("<controls:Toast", "a change made in the window is confirmed in the window");
    }

    [Fact]
    public void The_menu_opens_the_three_pages_and_shows_the_privacy_level()
    {
        string menu = File.ReadAllText(View("Overlay", "OverlayMenuView.xaml"));

        menu.Should().Contain("{Binding OpenStatusCommand}");
        menu.Should().Contain("{Binding OpenHistoryCommand}");
        menu.Should().Contain("{Binding OpenSettingsCommand}");
        menu.Should().Contain("{Binding StatusPrivacyValue}", "the level in use is visible without opening the window");
        menu.Should().Contain("{Binding RearmCircuitCommand}", "a safety stop can be resumed from the menu");
    }

    [Theory]
    [InlineData("Status_ProtectionSection")]
    [InlineData("Status_ApprovalOn")]
    [InlineData("Status_ApprovalOff")]
    [InlineData("Menu_PrivacyAutomation")]
    public void A_text_of_the_status_page_and_of_the_menu_exists_in_english_and_french(string key)
    {
        Texts("Strings.resx").Should().ContainKey(key).WhoseValue.Should().NotBeNullOrWhiteSpace();
        Texts("Strings.fr.resx").Should().ContainKey(key).WhoseValue.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("Nav_Activity")]
    [InlineData("Nav_Approvals")]
    [InlineData("Activity_Title")]
    [InlineData("Activity_Subtitle")]
    [InlineData("Approvals_Title")]
    [InlineData("Approvals_Subtitle")]
    [InlineData("Approvals_EmptyTitle")]
    [InlineData("Approvals_EmptyBody")]
    [InlineData("Menu_Activity")]
    [InlineData("Menu_About")]
    [InlineData("Menu_Settings")]
    [InlineData("Settings_WindowSection")]
    [InlineData("Settings_AdvancedSection")]
    [InlineData("Settings_NotificationsLabel")]
    [InlineData("Settings_NotificationsDescription")]
    [InlineData("Settings_FolderWriteLabel")]
    [InlineData("Settings_FolderRemoveLabel")]
    public void A_text_of_a_page_or_a_control_that_is_gone_is_removed_in_both_languages(string key)
    {
        Texts("Strings.resx").Should().NotContainKey(key);
        Texts("Strings.fr.resx").Should().NotContainKey(key);
    }

    [Fact]
    public void Every_text_key_the_view_model_asks_for_exists()
    {
        // A key that is missing shows as its own name in the window: caught here, not by a user.
        Dictionary<string, string> texts = Texts("Strings.resx");
        var missing = new List<string>();
        foreach (string file in Directory.GetFiles(UiRoot(), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                File.ReadAllText(file),
                "UiStrings\\.(?:Get|Format)\\(\\s*\"([A-Za-z0-9_]+)\"\\s*[,)]"))
            {
                string key = match.Groups[1].Value;
                if (!texts.ContainsKey(key))
                {
                    missing.Add(Path.GetFileName(file) + ": " + key);
                }
            }
        }

        missing.Should().BeEmpty();
    }

    private static Dictionary<string, string> Texts(string file) =>
        XDocument.Load(Path.Combine(UiRoot(), "Resources", file)).Root!.Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static string View(string folder, string file) => Path.Combine(UiRoot(), folder, file);

    private static string UiRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "src", "BIMproxy.Revit.UI");
    }
}
