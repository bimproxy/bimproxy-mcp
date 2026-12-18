// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>
/// Rules of the views that a reader of the XAML can check without a window: accessible names, texts in both
/// languages, one way to draw a choice. See docs/contributing/ui-design.md.
/// </summary>
public sealed class UiDesignRulesTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Theory]
    [InlineData("ToggleButton", "Bn.Switch", "a switch is announced with what it turns on")]
    [InlineData("Button", "Bn.Button.Icon", "a button that shows only an icon needs a name")]
    [InlineData("TextBox", "Bn.NumberInput", "a number field is announced with what it limits")]
    [InlineData("TextBox", "Bn.TextInput", "a text field is announced with what it holds")]
    [InlineData("TextBox", "Bn.SearchBox", "a search field is announced with what it searches")]
    public void A_control_without_visible_text_of_its_own_has_a_screen_reader_name(string element, string style, string because)
    {
        var offenders = new List<string>();
        foreach (string file in ViewFiles())
        {
            foreach (XElement control in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants(Presentation + element))
            {
                string? used = (string?)control.Attribute("Style");
                if (used is null || !used.Contains(style + "}", StringComparison.Ordinal))
                {
                    continue;
                }

                if (control.Attribute("AutomationProperties.Name") is null)
                {
                    offenders.Add(Path.GetFileName(file) + ":" + ((System.Xml.IXmlLineInfo)control).LineNumber);
                }
            }
        }

        offenders.Should().BeEmpty(because);
    }

    [Fact]
    public void A_choice_among_a_few_is_one_tab_stop()
    {
        // Choice rows behave as one radio group: Tab enters the group once, the arrow keys move inside it.
        var offenders = new List<string>();
        int groups = 0;
        foreach (string file in ViewFiles())
        {
            XDocument document = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (XElement row in document.Descendants().Where(e => e.Name.LocalName == "ChoiceRow"))
            {
                XElement? parent = row.Parent;
                bool grouped = parent is not null
                    && (string?)parent.Attribute("KeyboardNavigation.TabNavigation") == "Once"
                    && (string?)parent.Attribute("KeyboardNavigation.DirectionalNavigation") == "Cycle"
                    && parent.Attribute("AutomationProperties.Name") is not null;
                if (!grouped)
                {
                    offenders.Add(Path.GetFileName(file) + ":" + ((System.Xml.IXmlLineInfo)row).LineNumber);
                }
                else
                {
                    groups++;
                }
            }
        }

        groups.Should().BeGreaterThan(0, "the privacy level is drawn with choice rows");
        offenders.Should().BeEmpty("choice rows sit in a named group with Tab once and arrows cycling");
    }

    [Fact]
    public void A_choice_row_takes_its_selection_from_the_view_model_only()
    {
        // The selection is never written by the view: a choice that needs a confirmation (privacy Open, expert mode)
        // stays on the previous value until the view model says otherwise.
        foreach (string file in ViewFiles())
        {
            foreach (XElement row in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "ChoiceRow"))
            {
                string selected = (string?)row.Attribute("IsSelected") ?? string.Empty;
                selected.Should().Contain("Mode=OneWay", "{0} binds IsSelected one way", Path.GetFileName(file));
                row.Attribute("Command").Should().NotBeNull("{0}: a choice row asks the view model", Path.GetFileName(file));
            }
        }
    }

    [Theory]
    [InlineData("Settings_DisplaySection")]
    [InlineData("Settings_SafetyLimitsTitle")]
    [InlineData("Settings_SafetyLimitsSummary")]
    [InlineData("Settings_ThresholdsFooter")]
    [InlineData("Settings_CircuitBreakerFooter")]
    [InlineData("Settings_BackAutomation")]
    [InlineData("Settings_FolderWriteShort")]
    [InlineData("Settings_FolderWriteAutomation")]
    [InlineData("Settings_FolderRemoveAutomation")]
    public void A_text_of_the_settings_page_exists_in_english_and_french(string key)
    {
        string english = Texts("Strings.resx")[key];
        string french = Texts("Strings.fr.resx")[key];

        english.Should().NotBeNullOrWhiteSpace();
        french.Should().NotBeNullOrWhiteSpace();
        Placeholders(french).Should().BeEquivalentTo(Placeholders(english), "{0} takes the same values in both languages", key);
    }

    [Fact]
    public void Every_text_takes_the_same_values_in_english_and_french()
    {
        Dictionary<string, string> english = Texts("Strings.resx");
        Dictionary<string, string> french = Texts("Strings.fr.resx");

        string[] offenders = english.Keys
            .Where(key => french.ContainsKey(key) && !Placeholders(english[key]).SequenceEqual(Placeholders(french[key])))
            .ToArray();

        offenders.Should().BeEmpty("a French text formats the same values as its English text");
    }

    [Fact]
    public void The_safety_limits_summary_shows_both_thresholds()
    {
        Placeholders(Texts("Strings.resx")["Settings_SafetyLimitsSummary"]).Should().Equal("{0}", "{1}");
    }

    private static string[] Placeholders(string text) =>
        Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).Distinct().OrderBy(v => v, StringComparer.Ordinal).ToArray();

    private static Dictionary<string, string> Texts(string file) =>
        XDocument.Load(Path.Combine(UiRoot(), "Resources", file)).Root!.Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Element("value") ?? string.Empty, StringComparer.Ordinal);

    // Every view: the themes hold styles (no control instance to name), bin and obj hold build output.
    private static string[] ViewFiles() =>
        Directory.GetFiles(UiRoot(), "*.xaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "Themes" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToArray();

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
