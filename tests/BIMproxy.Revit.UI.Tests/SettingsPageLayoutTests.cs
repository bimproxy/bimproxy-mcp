// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.Themes;
using BIMproxy.Revit.UI.Views;

namespace BIMproxy.Revit.UI.Tests;

/// <summary>
/// The Settings page is rendered off screen in both languages, at several widths, with the Open privacy warning shown
/// or not, with approval off and on (both scopes); no two controls may overlap, in the page and in the left rail that
/// holds the language menu. Set <c>BIMPROXY_UI_SHOTS</c> to a folder to also get the pictures.
/// </summary>
public sealed class SettingsPageLayoutTests
{
    private const double PageHeight = 2800;
    private const double MinimumGroupGap = 8;

    /// <summary>Host kinds: the page alone (narrow panel widths) or the real expanded view that contains it.</summary>
    public static TheoryData<string, string, double, string, bool, string> Cases()
    {
        var data = new TheoryData<string, string, double, string, bool, string>();
        foreach (string language in new[] { "fr", "en" })
        {
            foreach (string level in new[] { "protected", "open" })
            {
                // Approval on unfolds the Approval group: both scopes change the description under the deletion row.
                foreach ((bool approval, string scope) in new[] { (false, "limits"), (true, "limits"), (true, "every") })
                {
                    data.Add(language, "page", 300, level, approval, scope);
                    data.Add(language, "page", 724, level, approval, scope);
                    data.Add(language, "expanded", 900, level, approval, scope);
                    data.Add(language, "expanded", 1200, level, approval, scope);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Controls_do_not_overlap(string language, string host, double width, string level, bool approval, string scope)
    {
        IReadOnlyList<string> overlaps = Array.Empty<string>();
        string state = NewStateFolder();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approval, language, ScopeOf(scope));
            if (level == "open")
            {
                vm.SetPrivacyLevelCommand.Execute("open");
            }

            vm.SelectedPage = ExpandedPage.Settings;
            overlaps = LayoutAndFindOverlaps(vm, host, width, out FrameworkElement root);

            string? shots = Environment.GetEnvironmentVariable(LayoutProbe.ShotsFolderVariable);
            if (!string.IsNullOrEmpty(shots) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BIMPROXY_UI_SHOTS_ONLY_NAMED")))
            {
                string name = string.Create(CultureInfo.InvariantCulture, $"{Environment.GetEnvironmentVariable("BIMPROXY_UI_SHOTS_PREFIX")}{language}-{host}-{width:0}-{level}{(approval ? "-approval-" + scope : string.Empty)}.png");
                LayoutProbe.SavePng(root, Path.Combine(shots, name));
            }
        });

        overlaps.Should().BeEmpty("no control of the Settings page or of the rail may overlap another one:{0}{1}", Environment.NewLine, string.Join(Environment.NewLine, overlaps));
    }

    /// <summary>Every switch on (approval with its rows, worksharing, display, updates): the longest texts in both languages, still no overlap.</summary>
    [Theory]
    [InlineData("fr", "page", 300, "limits")]
    [InlineData("fr", "expanded", 900, "limits")]
    [InlineData("fr", "expanded", 900, "every")]
    [InlineData("en", "page", 300, "every")]
    [InlineData("en", "expanded", 900, "limits")]
    public void Controls_do_not_overlap_with_every_switch_on(string language, string host, double width, string scope)
    {
        IReadOnlyList<string> overlaps = Array.Empty<string>();
        string state = NewStateFolder();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true, language, ScopeOf(scope), central: true, updates: true);
            vm.SelectedPage = ExpandedPage.Settings;
            overlaps = LayoutAndFindOverlaps(vm, host, width, out _);
        });

        overlaps.Should().BeEmpty("no control may overlap another one:{0}{1}", Environment.NewLine, string.Join(Environment.NewLine, overlaps));
    }

    /// <summary>The number sits next to the choice it belongs to, on the same line, and goes away with "every time".</summary>
    [Theory]
    [InlineData("fr")]
    [InlineData("en")]
    public void The_deletion_number_sits_next_to_its_choice(string language)
    {
        string state = NewStateFolder();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true, language);
            vm.SelectedPage = ExpandedPage.Settings;
            var page = new SettingsPage { DataContext = vm };
            ThemeManager.ApplyToElement(page, BimproxyTheme.Light);
            LayoutProbe.Layout(page, 724, PageHeight);

            var picker = (ComboBox)page.FindName("ApprovalScopePicker");
            var number = (TextBox)page.FindName("MaxDeleteField");
            Rect pickerBounds = picker.TransformToAncestor(page).TransformBounds(new Rect(0, 0, picker.ActualWidth, picker.ActualHeight));
            Rect numberBounds = number.TransformToAncestor(page).TransformBounds(new Rect(0, 0, number.ActualWidth, number.ActualHeight));
            number.Text.Should().Be("20");
            numberBounds.Left.Should().BeInRange(pickerBounds.Right, pickerBounds.Right + 12);
            Math.Abs(((numberBounds.Top + numberBounds.Bottom) / 2) - ((pickerBounds.Top + pickerBounds.Bottom) / 2)).Should().BeLessThan(2, "same line");
            picker.Items.Cast<ComboBoxItem>().Select(i => (string)i.Content).Should().Equal(
                language == "fr" ? new[] { "Plus de", "À chaque fois" } : new[] { "More than", "Every time" });

            vm.ApprovalDestructiveScopeIndex = 1;
            LayoutProbe.Layout(page, 724, PageHeight);
            number.Visibility.Should().Be(Visibility.Collapsed);
        });
    }

    /// <summary>The two numbers belong to the cards: no card for deletions and large changes, no number on the page.</summary>
    [Fact]
    public void The_numbers_go_away_with_the_cards()
    {
        string state = NewStateFolder();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true, "en");
            vm.SelectedPage = ExpandedPage.Settings;
            var page = new SettingsPage { DataContext = vm };
            ThemeManager.ApplyToElement(page, BimproxyTheme.Light);
            LayoutProbe.Layout(page, 724, PageHeight);
            var number = (TextBox)page.FindName("MaxModifyField");
            number.ActualHeight.Should().BeGreaterThan(0);
            CollectTexts(page).Should().Contain("Change");

            vm.ApprovalModeDestructive = false;
            LayoutProbe.Layout(page, 724, PageHeight);
            CollectTexts(page).Should().NotContain("Change");

            vm.ApprovalModeDestructive = true;
            vm.ApprovalModeEnabled = false;
            LayoutProbe.Layout(page, 724, PageHeight);
            CollectTexts(page).Should().NotContain("Change").And.NotContain("Delete");
        });
    }

    /// <summary>"Travail partagé" is a group of its own right after the approval group; "Affichage" keeps one row.</summary>
    [Theory]
    [InlineData("fr")]
    [InlineData("en")]
    public void Worksharing_is_its_own_group_after_the_approval_group(string language)
    {
        string state = NewStateFolder();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: false, language);
            vm.SelectedPage = ExpandedPage.Settings;
            var page = new SettingsPage { DataContext = vm };
            ThemeManager.ApplyToElement(page, BimproxyTheme.Light);
            LayoutProbe.Layout(page, 724, PageHeight);

            List<string> headers = CollectGroups(page).Select(g => g.Header).ToList();
            string worksharing = language == "fr" ? "Travail partagé" : "Worksharing";
            string approval = language == "fr" ? "Votre autorisation" : "Your approval";
            string display = language == "fr" ? "Affichage" : "Display";
            headers.Should().Contain(worksharing);
            headers.IndexOf(worksharing).Should().Be(headers.IndexOf(approval) + 1, "worksharing comes right after approval");
            headers.IndexOf(display).Should().BeGreaterThan(headers.IndexOf(approval));

            var rowsOf = CollectGroups(page).ToDictionary(g => g.Header, g => g.Rows);
            rowsOf[display].Should().Be(1, "Display keeps only the live view switch");
            rowsOf[worksharing].Should().Be(1);
        });
    }

    /// <summary>The language menu sits at the foot of the left rail, above the AI access switch, inside the rail.</summary>
    [Theory]
    [InlineData("fr", 900)]
    [InlineData("en", 900)]
    [InlineData("en", 1200)]
    public void The_language_menu_sits_at_the_foot_of_the_rail_above_the_access_switch(string language, double width)
    {
        string state = NewStateFolder();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: false, language);
            vm.SelectedPage = ExpandedPage.Settings;
            var view = new ExpandedView { DataContext = vm };
            ThemeManager.ApplyToElement(view, BimproxyTheme.Light);
            LayoutProbe.Layout(view, width, 700);

            var picker = (ComboBox)view.FindName("LanguagePicker");
            var rail = (FrameworkElement)view.FindName("RailZone");
            Rect pickerBounds = picker.TransformToAncestor(view).TransformBounds(new Rect(0, 0, picker.ActualWidth, picker.ActualHeight));
            Rect railBounds = rail.TransformToAncestor(view).TransformBounds(new Rect(0, 0, rail.ActualWidth, rail.ActualHeight));

            picker.Visibility.Should().Be(Visibility.Visible);
            railBounds.Contains(pickerBounds).Should().BeTrue("the picker stays inside the rail");
            picker.GetValue(System.Windows.Automation.AutomationProperties.NameProperty).Should().Be(language == "fr" ? "Langue" : "Language");
            picker.SelectedItem.Should().BeSameAs(vm.SelectedLanguage);
            picker.Items.Count.Should().Be(2);
            picker.Focusable.Should().BeTrue("the menu is reachable with the keyboard");

            // The picker sits above the AI access switch (the last control of the rail).
            ToggleSwitchBounds(view, view).Should().NotBeEmpty();
            pickerBounds.Bottom.Should().BeLessThanOrEqualTo(ToggleSwitchBounds(view, view).Max(b => b.Top) + 0.5);
        });
    }

    /// <summary>Saves the whole expanded Settings page (sidebar included) at 900 px for the pictures asked by the maintainer; only when <c>BIMPROXY_UI_SHOTS</c> is set.</summary>
    [Fact]
    public void Whole_page_pictures_are_saved_when_asked()
    {
        string? shots = Environment.GetEnvironmentVariable(LayoutProbe.ShotsFolderVariable);
        if (string.IsNullOrEmpty(shots))
        {
            return;
        }

        string state = NewStateFolder();
        StaThread.Run(() =>
        {
            Shoot(state, shots, "polish-fr-default", "fr", approval: false, ApprovalDestructiveScope.NeedsHuman, everythingOn: false);
            Shoot(state, shots, "polish-fr-all-on-scope-above-the-limits", "fr", approval: true, ApprovalDestructiveScope.NeedsHuman, everythingOn: true);
            Shoot(state, shots, "polish-fr-all-on-scope-every-deletion", "fr", approval: true, ApprovalDestructiveScope.All, everythingOn: true);
            Shoot(state, shots, "polish-en-default", "en", approval: false, ApprovalDestructiveScope.NeedsHuman, everythingOn: false);
            Shoot(state, shots, "polish-fr-dark", "fr", approval: true, ApprovalDestructiveScope.NeedsHuman, everythingOn: true, BimproxyTheme.Dark);
            Shoot(state, shots, "polish-fr-light", "fr", approval: true, ApprovalDestructiveScope.NeedsHuman, everythingOn: true);
            ShootOpenList(state, shots, "polish-list-dark", BimproxyTheme.Dark);
            ShootOpenList(state, shots, "polish-list-light", BimproxyTheme.Light);
        });
    }

    /// <summary>The Settings page and the rail are drawn at once in the language the view model holds: nothing keeps the other language after a switch.</summary>
    [Theory]
    [InlineData("en", "fr")]
    [InlineData("fr", "en")]
    public void A_live_language_switch_changes_every_visible_text_of_every_page(string from, string to)
    {
        string state = NewStateFolder();
        StaThread.Run(() =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true, from, ApprovalDestructiveScope.All, central: true, updates: true);
            var view = new ExpandedView { DataContext = vm };
            ThemeManager.ApplyToElement(view, BimproxyTheme.Light);

            HashSet<string> leftOver = TextsOnlyIn(from, to);
            foreach (ExpandedPage page in new[] { ExpandedPage.Status, ExpandedPage.History, ExpandedPage.Reports, ExpandedPage.Settings })
            {
                vm.SelectedPage = page;
                LayoutProbe.Layout(view, 1000, 2800);
                List<string> before = CollectTexts(view).ToList();
                before.Should().NotBeEmpty();

                vm.SelectedLanguage = vm.LanguageChoices.Single(l => l.Code == to);
                view.UpdateLayout();
                IEnumerable<string> after = CollectTexts(view);
                after.Where(leftOver.Contains).Should().BeEmpty("a text of the {0} page is still in {1} after the switch", page, from);

                vm.SelectedLanguage = vm.LanguageChoices.Single(l => l.Code == from);
                view.UpdateLayout();
            }
        });
    }

    private static void Shoot(string state, string shots, string name, string language, bool approval, ApprovalDestructiveScope scope, bool everythingOn, BimproxyTheme theme = BimproxyTheme.Light)
    {
        string folder = Path.Combine(state, name);
        var vm = PanelFixture.Create(folder, PrivacyLevel.Protected, approval, language, scope, central: everythingOn, updates: everythingOn);
        vm.SelectedPage = ExpandedPage.Settings;
        var view = new ExpandedView { DataContext = vm };
        ThemeManager.ApplyToElement(view, theme);
        LayoutProbe.Layout(view, 900, PageHeight);

        // Cut the picture where the page ends instead of leaving a white tail.
        double extent = CollectScrollViewers(view).Where(s => s.IsVisible || s.Visibility == Visibility.Visible).Select(s => s.ExtentHeight).DefaultIfEmpty(PageHeight).Max();
        LayoutProbe.Layout(view, 900, Math.Max(700, Math.Ceiling(extent) + 8));
        LayoutProbe.SavePng(view, Path.Combine(shots, name + ".png"));
    }

    /// <summary>The open list of the deletion choice, drawn alone (a popup is not part of the page picture).</summary>
    private static void ShootOpenList(string state, string shots, string name, BimproxyTheme theme)
    {
        var vm = PanelFixture.Create(Path.Combine(state, name), PrivacyLevel.Protected, approvalMode: true, "fr");
        vm.SelectedPage = ExpandedPage.Settings;
        var page = new SettingsPage { DataContext = vm };
        ThemeManager.ApplyToElement(page, theme);
        LayoutProbe.Layout(page, 724, PageHeight);
        var picker = (ComboBox)page.FindName("ApprovalScopePicker");
        var popup = (System.Windows.Controls.Primitives.Popup)picker.Template.FindName("PART_Popup", picker);
        var content = (FrameworkElement)popup.Child;
        popup.Child = null;
        var frame = new Border { Child = content, DataContext = picker };
        ThemeManager.ApplyToElement(frame, theme);
        frame.SetResourceReference(Border.BackgroundProperty, "Bn.Surface");
        LayoutProbe.Layout(frame, 160, 110);
        LayoutProbe.SavePng(frame, Path.Combine(shots, name + ".png"));
    }

    private static List<string> LayoutAndFindOverlaps(PanelViewModel vm, string host, double width, out FrameworkElement root)
    {
        SettingsPage page;
        if (host == "expanded")
        {
            root = new ExpandedView { DataContext = vm };
            ThemeManager.ApplyToElement(root, BimproxyTheme.Light);
            LayoutProbe.Layout(root, width, PageHeight);
            page = FindPage(root);
        }
        else
        {
            page = new SettingsPage { DataContext = vm };
            root = page;
            ThemeManager.ApplyToElement(root, BimproxyTheme.Light);
            LayoutProbe.Layout(root, width, PageHeight);
        }

        List<string> found = LayoutProbe.FindOverlaps(page, root).Concat(CardGaps(page, root)).ToList();
        if (host == "expanded")
        {
            // The left rail too: navigation, language menu and access switch.
            var rail = (FrameworkElement)root.FindName("RailZone");
            found.AddRange(LayoutProbe.FindOverlaps(rail, root));
        }

        return found;
    }

    private static ApprovalDestructiveScope ScopeOf(string scope) =>
        scope == "every" ? ApprovalDestructiveScope.All : ApprovalDestructiveScope.NeedsHuman;

    private static string NewStateFolder() =>
        Path.Combine(Path.GetTempPath(), "bimproxy-ui-tests", Guid.NewGuid().ToString("N"));

    /// <summary>Two cards that touch read as one overlapping block: consecutive group cards need a visible gap.</summary>
    private static IEnumerable<string> CardGaps(SettingsPage page, FrameworkElement root)
    {
        List<(double Top, double Bottom)> groups = LayoutProbe.GroupCardBounds(page, root)
            .OrderBy(r => r.Top)
            .Select(r => (r.Top, r.Bottom))
            .ToList();
        for (int i = 1; i < groups.Count; i++)
        {
            double gap = groups[i].Top - groups[i - 1].Bottom;
            if (gap < MinimumGroupGap)
            {
                yield return string.Create(CultureInfo.InvariantCulture, $"Settings cards {i} and {i + 1} are only {gap:0.#} px apart (minimum {MinimumGroupGap} px)");
            }
        }
    }

    /// <summary>The visible texts under <paramref name="root"/> (a collapsed element hides what it holds).</summary>
    private static IEnumerable<string> CollectTexts(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { Visibility: not Visibility.Visible })
            {
                continue;
            }

            if (child is TextBlock { Text.Length: > 0 } block)
            {
                yield return block.Text;
            }

            foreach (string inner in CollectTexts(child))
            {
                yield return inner;
            }
        }
    }

    private static IEnumerable<ScrollViewer> CollectScrollViewers(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { Visibility: not Visibility.Visible })
            {
                continue;
            }

            if (child is ScrollViewer viewer)
            {
                yield return viewer;
            }

            foreach (ScrollViewer inner in CollectScrollViewers(child))
            {
                yield return inner;
            }
        }
    }

    /// <summary>Bounds of the switches of the rail (the AI access switch is the lowest).</summary>
    private static List<Rect> ToggleSwitchBounds(FrameworkElement root, FrameworkElement coordinateRoot)
    {
        var rail = (FrameworkElement)root.FindName("RailZone");
        var bounds = new List<Rect>();
        foreach (System.Windows.Controls.Primitives.ToggleButton toggle in Descendants<System.Windows.Controls.Primitives.ToggleButton>(rail))
        {
            if (toggle.TemplatedParent is null && toggle.ActualWidth > 0)
            {
                bounds.Add(toggle.TransformToAncestor(coordinateRoot).TransformBounds(new Rect(0, 0, toggle.ActualWidth, toggle.ActualHeight)));
            }
        }

        return bounds;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (T inner in Descendants<T>(child))
            {
                yield return inner;
            }
        }
    }

    /// <summary>Header and number of rows of every visible settings group of the page, in order.</summary>
    private static IEnumerable<(string Header, int Rows)> CollectGroups(DependencyObject page)
    {
        foreach (Controls.SettingsGroup group in Descendants<Controls.SettingsGroup>(page).Where(g => g.Visibility == Visibility.Visible))
        {
            int rows = Descendants<Controls.SettingRow>(group).Count() + Descendants<Controls.NavRow>(group).Count();
            yield return (group.Header, rows);
        }
    }

    /// <summary>The texts that exist in <paramref name="from"/> and differ in <paramref name="to"/>: if one is still drawn after the switch, it was not refreshed.</summary>
    private static HashSet<string> TextsOnlyIn(string from, string to)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        CultureInfo fromCulture = CultureInfo.GetCultureInfo(from);
        CultureInfo toCulture = CultureInfo.GetCultureInfo(to);
        foreach (string key in ResourceKeys())
        {
            string a = UiStrings.Get(key, fromCulture);
            string b = UiStrings.Get(key, toCulture);
            if (a.Length > 3 && !string.Equals(a, b, StringComparison.Ordinal) && !a.Contains('{', StringComparison.Ordinal))
            {
                _ = result.Add(a);
            }
        }

        return result;
    }

    private static IEnumerable<string> ResourceKeys()
    {
        System.Resources.ResourceSet? set = new System.Resources.ResourceManager("BIMproxy.Revit.UI.Resources.Strings", typeof(UiStrings).Assembly)
            .GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);
        foreach (System.Collections.DictionaryEntry entry in set!)
        {
            yield return (string)entry.Key;
        }
    }

    private static SettingsPage FindPage(DependencyObject root) =>
        Descendants<SettingsPage>(root).FirstOrDefault() ?? throw new InvalidOperationException("The expanded view does not contain the Settings page.");
}
