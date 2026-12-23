// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests;

public sealed class ConfirmationPromptTextTests
{
    private static readonly ConfirmationPromptInfo Deletion =
        new("Delete 60 elements.", "0", "0", "60", false, "Above the deletion threshold (50).", null, "Destructive", "delete_elements", UndoInRevit: true);

    [Fact]
    public void English_windows_gets_the_english_prompt_with_the_summary_and_the_reason()
    {
        string text = ConfirmationFlow.BuildPromptMessage(Deletion, CultureInfo.GetCultureInfo("en-US"));

        text.Should().StartWith("Delete 60 elements. Above the deletion threshold (50).")
            .And.Contain("delete 60")
            .And.Contain("use Ctrl+Z in Revit to restore deletions");
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("fr-CA")]
    [InlineData("fr-BE")]
    public void French_windows_gets_a_french_prompt_without_english_words(string culture)
    {
        string text = ConfirmationFlow.BuildPromptMessage(Deletion, CultureInfo.GetCultureInfo(culture));

        text.Should().StartWith("BIMproxy demande votre accord")
            .And.Contain("60 suppression(s)")
            .And.Contain("Ctrl+Z dans Revit remet les éléments supprimés")
            .And.NotContain("Delete").And.NotContain("threshold");
    }

    [Fact]
    public void A_reversible_change_says_how_to_undo_it_in_french()
    {
        ConfirmationPromptInfo creation = Deletion with { DeleteCount = "0", CreateCount = "4", Reversible = true };

        ConfirmationFlow.BuildPromptMessage(creation, CultureInfo.GetCultureInfo("fr-FR"))
            .Should().Contain("4 création(s)").And.Contain("« Annuler cette action » ou Ctrl+Z");
    }

    [Fact]
    public void A_file_operation_never_promises_that_revit_can_undo_it()
    {
        ConfirmationPromptInfo save = Deletion with { DeleteCount = "0", UndoInRevit = false };

        ConfirmationFlow.BuildPromptMessage(save, CultureInfo.GetCultureInfo("fr-FR")).Should().Contain("Pas annulable.").And.NotContain("Ctrl+Z");
        ConfirmationFlow.BuildPromptMessage(save).Should().Contain("Cannot be undone.").And.NotContain("Ctrl+Z");
    }

    [Fact]
    public void Any_other_language_falls_back_to_english()
    {
        ConfirmationFlow.BuildPromptMessage(Deletion, CultureInfo.GetCultureInfo("de-DE")).Should().StartWith("Delete 60 elements.");
        ConfirmationFlow.BuildPromptMessage(Deletion).Should().StartWith("Delete 60 elements.");
    }
}
