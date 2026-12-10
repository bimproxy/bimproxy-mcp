// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>Rules of the navigation inside the Settings page: one level down, back, and a reset when the page is left.</summary>
public sealed class SettingsNavigationTests
{
    [Fact]
    public void The_settings_page_opens_on_its_main_list()
    {
        var navigation = new SettingsNavigation();

        navigation.Current.Should().Be(SettingsSubPage.Main);
        navigation.CanGoBack.Should().BeFalse("there is nothing to go back to from the main list");
    }

    [Theory]
    [InlineData(SettingsSubPage.SafetyLimits)]
    [InlineData(SettingsSubPage.Expert)]
    public void Opening_a_sub_page_shows_it_and_allows_going_back(SettingsSubPage page)
    {
        var navigation = new SettingsNavigation();

        navigation.Open(page).Should().BeTrue();

        navigation.Current.Should().Be(page);
        navigation.CanGoBack.Should().BeTrue();
    }

    [Fact]
    public void Opening_the_sub_page_already_shown_changes_nothing()
    {
        var navigation = new SettingsNavigation();
        navigation.Open(SettingsSubPage.Expert);

        navigation.Open(SettingsSubPage.Expert).Should().BeFalse("the view is not notified for nothing");
        navigation.Current.Should().Be(SettingsSubPage.Expert);
    }

    [Fact]
    public void Back_returns_to_the_main_list_and_only_once()
    {
        var navigation = new SettingsNavigation();
        navigation.Open(SettingsSubPage.SafetyLimits);

        navigation.Back().Should().BeTrue();
        navigation.Current.Should().Be(SettingsSubPage.Main);
        navigation.Back().Should().BeFalse("the main list has no parent");
    }

    [Theory]
    [InlineData(SettingsSubPage.SafetyLimits)]
    [InlineData(SettingsSubPage.Expert)]
    public void Leaving_the_settings_page_forgets_the_sub_page(SettingsSubPage page)
    {
        var navigation = new SettingsNavigation();
        navigation.Open(page);

        navigation.LeavePage().Should().BeTrue();

        navigation.Current.Should().Be(SettingsSubPage.Main, "coming back to Settings never lands on a sub-page opened earlier");
    }

    [Fact]
    public void Leaving_the_settings_page_from_its_main_list_changes_nothing()
    {
        new SettingsNavigation().LeavePage().Should().BeFalse();
    }

    [Fact]
    public void One_sub_page_replaces_the_other_without_a_second_level()
    {
        var navigation = new SettingsNavigation();
        navigation.Open(SettingsSubPage.SafetyLimits);
        navigation.Open(SettingsSubPage.Expert);

        navigation.Back();

        navigation.Current.Should().Be(SettingsSubPage.Main, "there is one level under Settings, not a stack");
    }
}
