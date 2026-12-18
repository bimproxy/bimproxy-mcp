// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>
/// Accessibility rules that the XAML can prove without a window: every control a user can act on has a name for
/// screen readers, pages and groups are headings, a question defaults to its safe answer, and the expert mode page
/// offers each choice once. See docs/contributing/ui-design.md §5.
/// </summary>
public sealed class AccessibilityRulesTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Controls = "clr-namespace:BIMproxy.Revit.UI.Controls";

    private static readonly string[] NamedByContent = ["Button", "ToggleButton", "RadioButton", "CheckBox"];
    private static readonly string[] OtherInteractive = ["TextBox", "ComboBox", "ListBox", "Slider", "Hyperlink"];
    private static readonly string[] NamedByLabel = ["NavRow", "ChoiceRow"];

    [Fact]
    public void Every_control_a_user_can_act_on_has_a_screen_reader_name()
    {
        var offenders = new List<string>();
        int checkedControls = 0;
        foreach (string file in ViewFiles())
        {
            foreach (XElement element in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants())
            {
                string name = element.Name.LocalName;
                bool byContent = element.Name.Namespace == Presentation && NamedByContent.Contains(name);
                bool other = element.Name.Namespace == Presentation && OtherInteractive.Contains(name);
                bool byLabel = element.Name.Namespace == Controls && NamedByLabel.Contains(name);
                bool tab = element.Name.Namespace == Presentation && name == "TabItem";
                if (!byContent && !other && !byLabel && !tab)
                {
                    continue;
                }

                checkedControls++;
                bool named = element.Attribute("AutomationProperties.Name") is not null
                    || (byContent && element.Attribute("Content") is not null)
                    || (byLabel && element.Attribute("Label") is not null)
                    || (tab && element.Attribute("Header") is not null);
                if (!named)
                {
                    offenders.Add(Path.GetFileName(file) + ":" + ((IXmlLineInfo)element).LineNumber + " " + name);
                }
            }
        }

        checkedControls.Should().BeGreaterThan(40, "the views are read");
        offenders.Should().BeEmpty("a control without a name is read as \"button\" or \"edit\" and nothing else");
    }

    [Fact]
    public void Every_page_title_is_a_heading_of_level_1()
    {
        int titles = 0;
        foreach (string file in ViewFiles())
        {
            foreach (XElement title in XDocument.Load(file).Descendants(Presentation + "TextBlock")
                .Where(e => ((string?)e.Attribute("Style") ?? string.Empty).Contains("Bn.Text.PageTitle}", StringComparison.Ordinal)))
            {
                titles++;
                ((string?)title.Attribute(Controls + "Heading.Level")).Should().Be("1", "{0}: a page title is the first heading", Path.GetFileName(file));
            }
        }

        titles.Should().BeGreaterThanOrEqualTo(5, "Status, History, Settings and its two sub-pages");
    }

    [Fact]
    public void Every_group_title_is_a_heading_of_level_2()
    {
        string theme = File.ReadAllText(Path.Combine(UiRoot(), "Themes", "Controls.xaml"));
        int start = theme.IndexOf("<Style TargetType=\"controls:SettingsGroup\">", StringComparison.Ordinal);
        int end = theme.IndexOf("</Style>", start, StringComparison.Ordinal);

        start.Should().BeGreaterThan(0);
        theme.Substring(start, end - start).Should().Contain("controls:Heading.Level=\"2\"");
    }

    [Theory]
    [InlineData("PrivacySettingsSection.xaml", 1)]
    [InlineData("ExpertSettingsSection.xaml", 2)]
    public void A_question_in_a_warning_card_defaults_to_the_safe_answer(string view, int questions)
    {
        // Enter and Escape both keep things as they are; lowering a protection takes a deliberate click or Tab.
        XElement[] cards = XDocument.Load(Path.Combine(UiRoot(), "Views", view)).Descendants(Presentation + "Border")
            .Where(e => ((string?)e.Attribute("Style") ?? string.Empty).Contains("Bn.WarnCard}", StringComparison.Ordinal))
            .Where(e => e.Descendants(Presentation + "Button").Any())
            .ToArray();

        cards.Should().HaveCount(questions);
        foreach (XElement card in cards)
        {
            XElement[] buttons = card.Descendants(Presentation + "Button").ToArray();
            buttons.Should().HaveCount(2);

            XElement safe = buttons[0];
            ((string?)safe.Attribute("Command")).Should().Contain("Cancel", "the safe answer comes first");
            ((string?)safe.Attribute("IsDefault")).Should().Be("True");
            ((string?)safe.Attribute("IsCancel")).Should().Be("True");

            XElement risky = buttons[1];
            ((string?)risky.Attribute("Command")).Should().Contain("Confirm");
            risky.Attribute("IsDefault").Should().BeNull("the answer that lowers a protection is never the default");
            ((string?)card.Attribute("AutomationProperties.LiveSetting")).Should().Be("Assertive", "the question is announced when it appears");
        }
    }

    [Theory]
    [InlineData("SetExpertModeCommand", "off", "ask", "trust")]
    [InlineData("SetDialogModeCommand", "never", "rules", "ai")]
    public void The_expert_page_offers_each_choice_once_in_a_fixed_order(string command, string first, string second, string third)
    {
        string[] parameters = XDocument.Load(Path.Combine(UiRoot(), "Views", "ExpertSettingsSection.xaml")).Descendants(Controls + "ChoiceRow")
            .Where(e => ((string?)e.Attribute("Command") ?? string.Empty).Contains(command, StringComparison.Ordinal))
            .Select(e => (string?)e.Attribute("CommandParameter") ?? string.Empty)
            .ToArray();

        parameters.Should().Equal(first, second, third);
    }

    [Fact]
    public void The_answer_of_a_dialog_rule_is_picked_in_a_named_list()
    {
        XElement picker = XDocument.Load(Path.Combine(UiRoot(), "Views", "ExpertSettingsSection.xaml")).Descendants(Presentation + "ComboBox").Single();

        ((string?)picker.Attribute("Style")).Should().Contain("Bn.Picker}");
        ((string?)picker.Attribute("ItemsSource")).Should().Contain("Answers");
        ((string?)picker.Attribute("SelectedValue")).Should().Contain("Button").And.Contain("TwoWay");
        ((string?)picker.Attribute("SelectedValuePath")).Should().Be("Name");
        ((string?)picker.Attribute("AutomationProperties.Name")).Should().Contain("AnswerLabel");
    }

    [Fact]
    public void No_button_cycles_through_the_answers_any_more()
    {
        foreach (string file in Directory.GetFiles(UiRoot(), "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".xaml", StringComparison.Ordinal))
            .Where(path => !IsBuildOutput(path)))
        {
            File.ReadAllText(file).Should().NotContain("CycleButton", Path.GetFileName(file));
        }
    }

    [Theory]
    [InlineData("Bn.Segment")]
    [InlineData("Bn.Expander")]
    public void A_style_of_the_former_settings_is_gone(string style)
    {
        foreach (string file in Directory.GetFiles(UiRoot(), "*.xaml", SearchOption.AllDirectories).Where(path => !IsBuildOutput(path)))
        {
            string text = File.ReadAllText(file);
            text.Should().NotContain("x:Key=\"" + style + "\"", Path.GetFileName(file));
            text.Should().NotContain("{StaticResource " + style + "}", Path.GetFileName(file));
        }
    }

    [Fact]
    public void A_selected_choice_says_so_to_screen_readers()
    {
        string theme = File.ReadAllText(Path.Combine(UiRoot(), "Themes", "Controls.xaml"));
        int start = theme.IndexOf("<Style TargetType=\"controls:ChoiceRow\">", StringComparison.Ordinal);
        int end = theme.IndexOf("</Style>", start, StringComparison.Ordinal);

        theme.Substring(start, end - start).Should().Contain("AutomationProperties.ItemStatus").And.Contain("AutomationText.Selected");
    }

    [Theory]
    [InlineData("Settings_ExpertPermissionsSection")]
    [InlineData("Settings_ExpertDialogsSection")]
    [InlineData("Settings_ExpertRuleAnswerAutomation")]
    [InlineData("Automation_ScriptCode")]
    public void A_text_of_the_expert_page_exists_in_english_and_french(string key)
    {
        Texts("Strings.resx").Should().ContainKey(key).WhoseValue.Should().NotBeNullOrWhiteSpace();
        Texts("Strings.fr.resx").Should().ContainKey(key).WhoseValue.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void The_tooltip_of_the_cycling_button_is_removed_in_both_languages()
    {
        Texts("Strings.resx").Should().NotContainKey("Settings_ExpertRuleButtonTooltip");
        Texts("Strings.fr.resx").Should().NotContainKey("Settings_ExpertRuleButtonTooltip");
    }

    [Fact]
    public void A_row_of_the_history_list_says_its_action_state_and_time()
    {
        string theme = File.ReadAllText(Path.Combine(UiRoot(), "Themes", "Controls.xaml"));
        int start = theme.IndexOf("x:Key=\"Bn.ListRow\"", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0);
        theme[start..theme.IndexOf("</Style>", start, StringComparison.Ordinal)]
            .Should().Contain("Property=\"AutomationProperties.Name\" Value=\"{Binding AccessibleName}\"", "a list row is otherwise read as the name of its type");

        string model = File.ReadAllText(Path.Combine(UiRoot(), "ViewModels", "DisplayModels.cs"));
        model.Should().Contain("public string AccessibleName => IsDayHeader ? DayHeaderText : PlainLabel + \", \" + StateLabel + \", \" + TimeText;");
    }

    [Fact]
    public void A_list_that_only_holds_rows_is_never_a_tab_stop_without_a_name()
    {
        foreach (string file in ViewFiles())
        {
            foreach (XElement list in XDocument.Load(file).Descendants(Presentation + "ItemsControl"))
            {
                bool takesFocus = (string?)list.Attribute("Focusable") != "False" && (string?)list.Attribute("IsTabStop") != "False";
                bool named = list.Attribute(Presentation + "AutomationProperties.Name") is not null || list.Attribute("AutomationProperties.Name") is not null;
                (takesFocus && !named).Should().BeFalse("the list bound to {0} in {1} would be a tab stop with no name", (string?)list.Attribute("ItemsSource"), Path.GetFileName(file));
            }
        }
    }

    private static Dictionary<string, string> Texts(string file) =>
        XDocument.Load(Path.Combine(UiRoot(), "Resources", file)).Root!.Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static string[] ViewFiles() =>
        Directory.GetFiles(UiRoot(), "*.xaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "Themes" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !IsBuildOutput(path))
            .ToArray();

    private static bool IsBuildOutput(string path) =>
        path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        || path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal);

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
