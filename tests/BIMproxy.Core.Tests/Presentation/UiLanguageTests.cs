// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>
/// The language of the panel is English until the user picks another one in the panel; the choice is the only thing that
/// is kept in <c>ui.json</c> (the language of Revit or Windows is never read).
/// </summary>
public sealed class UiLanguageTests
{
    [Fact]
    public void No_file_means_English()
    {
        string missing = Path.Combine(Path.GetTempPath(), "bimproxy-ui-language-tests", Guid.NewGuid().ToString("N"), "ui.json");

        UiPreferences.Load(missing).Language.Should().Be("en");
        UiPreferences.Default.Language.Should().Be("en");
        UiPreferences.Parse(null).Language.Should().Be("en");
        UiPreferences.Parse("not json").Language.Should().Be("en");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"windowWidth\": 1100, \"isExpanded\": true, \"selectedPage\": \"Settings\", \"notificationsEnabled\": false}")]
    [InlineData("{\"language\": null}")]
    [InlineData("{\"language\": \"\"}")]
    [InlineData("{\"language\": \"de\"}")]
    public void An_old_file_without_a_language_or_with_an_unknown_one_means_English(string json)
    {
        UiPreferences.Parse(json).Language.Should().Be("en");
    }

    [Theory]
    [InlineData("fr", "fr")]
    [InlineData("FR", "fr")]
    [InlineData("fr-FR", "fr")]
    [InlineData("fr_CA", "fr")]
    [InlineData("en", "en")]
    [InlineData("en-US", "en")]
    public void A_file_with_an_explicit_choice_gives_that_choice(string stored, string expected)
    {
        UiPreferences.Parse("{\"language\": \"" + stored + "\"}").Language.Should().Be(expected);
    }

    [Fact]
    public void The_choice_round_trips_through_the_file_and_the_other_preferences_stay()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bimproxy-ui-language-tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "ui.json");
        try
        {
            UiPreferences chosen = UiPreferences.Default with { Language = "fr", WindowWidth = 1234, SelectedPage = ExpandedPage.Settings };
            chosen.TrySave(path).Should().BeTrue();

            UiPreferences loaded = UiPreferences.Load(path);
            loaded.Language.Should().Be("fr");
            loaded.WindowWidth.Should().Be(1234);
            loaded.SelectedPage.Should().Be(ExpandedPage.Settings);
            File.ReadAllText(path).Should().Contain("\"language\": \"fr\"");
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void A_language_that_is_not_supported_is_written_as_English()
    {
        (UiPreferences.Default with { Language = "xx" }).ToJson().Should().Contain("\"language\": \"en\"");
    }

    [Fact]
    public void The_names_are_written_in_their_own_language()
    {
        UiLanguage.Supported.Should().Equal("en", "fr");
        UiLanguage.NativeName("en").Should().Be("English");
        UiLanguage.NativeName("fr").Should().Be("Français");
    }
}
