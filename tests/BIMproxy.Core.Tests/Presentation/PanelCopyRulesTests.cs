// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>Copy rules of the panel: calm sentence case, French typography, plain words, honest and short footers.</summary>
public sealed class PanelCopyRulesTests
{
    private const char NoBreakSpace = ' ';

    [Fact]
    public void French_texts_use_a_non_breaking_space_before_colon_semicolon_question_and_exclamation_marks()
    {
        string[] offenders = Texts("Strings.fr.resx")
            .Where(pair => Regex.IsMatch(pair.Value, @"(?<=[\p{L}\p{N})}.…]) [:;?!]"))
            .Select(pair => pair.Key)
            .ToArray();

        offenders.Should().BeEmpty("a French text never breaks a line before : ; ? or !");
        Texts("Strings.fr.resx")["Error_circuit_open"].Should().Contain(NoBreakSpace + ":");
    }

    [Fact]
    public void No_text_shouts_with_an_exclamation_mark_or_a_word_in_capitals()
    {
        foreach (string file in new[] { "Strings.resx", "Strings.fr.resx" })
        {
            foreach ((string key, string value) in Texts(file))
            {
                value.Should().NotContain("!", "{0} in {1}", key, file);
                Regex.IsMatch(value, @"\b[A-ZÉÈ]{5,}\b").Should().BeFalse("{0} in {1} has a word in capitals: {2}", key, file, value);
            }
        }
    }

    [Fact]
    public void No_text_uses_internal_jargon_or_the_old_french_word_for_the_model()
    {
        string[] banned = ["egress", "rehydrat", "FreeText", "tripwire", "idempot", "payload", "maquette"];
        foreach (string file in new[] { "Strings.resx", "Strings.fr.resx" })
        {
            foreach ((string key, string value) in Texts(file))
            {
                banned.Where(word => value.Contains(word, StringComparison.OrdinalIgnoreCase)).Should().BeEmpty("{0} in {1}", key, file);
            }
        }
    }

    [Fact]
    public void The_privacy_footer_names_the_level_in_use_and_says_when_a_choice_applies_in_a_line_of_its_own()
    {
        Texts("Strings.resx").Should().NotContainKey("Settings_PrivacyNextStart");
        Texts("Strings.fr.resx").Should().NotContainKey("Settings_PrivacyNextStart");

        foreach (string file in new[] { "Strings.resx", "Strings.fr.resx" })
        {
            Dictionary<string, string> texts = Texts(file);
            texts["Settings_PrivacyPending"].Should().Contain("{0}");
        }

        Texts("Strings.resx")["Settings_PrivacyPending"].Should().Be("{0} from the next Revit start.");
        Texts("Strings.fr.resx")["Settings_PrivacyPending"].Should().Be("{0} à partir du prochain démarrage de Revit.");
    }

    [Fact]
    public void Each_privacy_level_says_what_it_does_and_the_open_level_says_that_real_names_leave()
    {
        Dictionary<string, string> english = Texts("Strings.resx");
        Dictionary<string, string> french = Texts("Strings.fr.resx");

        english["Settings_PrivacyLineProtected"].Should().Contain("replaced by aliases");
        english["Settings_PrivacyLineStrict"].Should().Contain("free text").And.Contain("sheet images").And.Contain("views, levels and types");
        english["Settings_PrivacyLineOpen"].Should().Contain("Nothing is masked").And.Contain("Real names").And.Contain("AI provider");
        french["Settings_PrivacyLineProtected"].Should().Contain("remplacés par des alias");
        french["Settings_PrivacyLineStrict"].Should().Contain("textes libres").And.Contain("images de feuilles").And.Contain("vues, niveaux et types");
        french["Settings_PrivacyLineOpen"].Should().Contain("Rien n'est masqué").And.Contain("vrais noms").And.Contain("fournisseur d'IA");

        // The text shared by the three choices must not promise protection the chosen level does not give.
        english["Settings_PrivacyDescription"].Should().NotContain("Before anything is sent").And.NotContain("personal data");
        french["Settings_PrivacyDescription"].Should().NotContain("Avant tout envoi").And.NotContain("données personnelles");
    }

    [Fact]
    public void The_update_footer_says_it_only_happens_when_the_switch_is_on_and_what_is_sent()
    {
        Texts("Strings.resx")["Settings_UpdatesDescription"].Should().ContainEquivalentOf("once a day").And.Contain("GitHub").And.Contain("or installed");
        Texts("Strings.fr.resx")["Settings_UpdatesDescription"].Should().ContainEquivalentOf("une fois par jour").And.Contain("GitHub").And.Contain("ni installé");
    }

    [Theory]
    [InlineData("Settings_PrivacyLineProtected")]
    [InlineData("Settings_PrivacyLineStrict")]
    [InlineData("Settings_PrivacyLineOpen")]
    [InlineData("Settings_PrivacyPending")]
    [InlineData("Settings_UpdatesDescription")]
    [InlineData("Settings_ApprovalEnabledDescription")]
    [InlineData("Settings_ApprovalFooter")]
    [InlineData("Settings_ApprovalWriteDescription")]
    [InlineData("Settings_ApprovalDestructiveDescription")]
    [InlineData("Settings_ApprovalDestructiveDescriptionAll")]
    [InlineData("Settings_ApprovalScriptDescription")]
    [InlineData("Settings_CentralActionsDescription")]
    [InlineData("Settings_ExpertRowDescription")]
    [InlineData("Settings_ThresholdsFooter")]
    [InlineData("Settings_CircuitBreakerFooter")]
    [InlineData("Settings_FoldersDescription")]
    [InlineData("Settings_LiveViewDescription")]
    public void A_second_line_or_footer_stays_within_the_length_budget_of_the_design(string key)
    {
        Texts("Strings.resx")[key].Length.Should().BeLessThanOrEqualTo(125, "{0} (English, budget 110 plus the room of a placeholder)", key);
        Texts("Strings.fr.resx")[key].Length.Should().BeLessThanOrEqualTo(140, "{0} (French, budget 130 plus the room of a placeholder)", key);
    }

    [Fact]
    public void The_approval_group_names_each_row_and_each_choice_in_plain_words()
    {
        Dictionary<string, string> en = Texts("Strings.resx");
        Dictionary<string, string> fr = Texts("Strings.fr.resx");
        (string Key, string French, string English)[] expected =
        [
            ("Settings_ApprovalSection", "Votre autorisation", "Your approval"),
            ("Settings_ApprovalEnabledLabel", "Approuver dans Revit", "Approve in Revit"),
            ("Settings_ApprovalEnabledDescription", "Une carte dans ce panneau attend votre clic avant que l'IA agisse.", "A card in this panel waits for your click before the AI acts."),
            ("Settings_ApprovalWriteLabel", "Chaque modification", "Every change"),
            ("Settings_ApprovalWriteDescription", "Créer, modifier, déplacer" + NoBreakSpace + ": une carte à chaque action.", "Create, modify, move: a card for each action."),
            ("Settings_ApprovalDestructiveLabel", "Suppressions et gros changements", "Deletions and large changes"),
            ("Settings_ApprovalScopeNeedsHuman", "Au-delà des limites", "Above the limits"),
            ("Settings_ApprovalScopeAll", "À chaque suppression", "Every deletion"),
            ("Settings_ApprovalScriptLabel", "Scripts", "Scripts"),
            ("Settings_ApprovalScriptDescription", "Chaque script attend votre clic.", "Each script waits for your click."),
            ("Settings_ApprovalFooter", "Sans carte, l'IA vous demande dans la conversation au-delà des limites.", "Without a card, the AI asks you in the conversation above the limits."),
            ("Settings_ApprovalDestructiveDescription", "Et toujours pour vues, feuilles, niveaux, familles et purge. Hors travail de l'IA.", "And always for views, sheets, levels, families and purge. The AI's own work excluded."),
            ("Settings_CentralActionsDescription", "Synchroniser, rendre vos éléments empruntés, activer le travail partagé. Votre accord à chaque fois.", "Sync, relinquish your borrowed elements, enable worksharing. Your approval each time."),
        ];
        foreach ((string key, string french, string english) in expected)
        {
            fr[key].Should().Be(french, key);
            en[key].Should().Be(english, key);
        }

        // The radio button shows the active privacy level: no line repeats it.
        en.Should().NotContainKey("Settings_PrivacyInUse");
        fr.Should().NotContainKey("Settings_PrivacyInUse");
    }

    [Fact]
    public void Worksharing_and_the_language_menu_are_named_in_both_languages()
    {
        Dictionary<string, string> en = Texts("Strings.resx");
        Dictionary<string, string> fr = Texts("Strings.fr.resx");

        fr["Settings_WorksharingSection"].Should().Be("Travail partagé");
        en["Settings_WorksharingSection"].Should().Be("Worksharing");
        fr["Settings_CentralActionsLabel"].Should().Be("Synchroniser avec le fichier central");
        en["Settings_CentralActionsLabel"].Should().Be("Synchronize with central");
        fr["Settings_CentralActionsDescription"].Should().StartWith("Synchroniser, rendre vos éléments empruntés, activer le travail partagé.");
        fr["Language_PickerAutomation"].Should().Be("Langue");
        en["Language_PickerAutomation"].Should().Be("Language");
    }

    [Fact]
    public void Every_row_description_of_the_settings_page_stays_on_a_line_or_two()
    {
        string[] keys =
        [
            "Settings_ApprovalEnabledDescription", "Settings_ApprovalWriteDescription", "Settings_ApprovalDestructiveDescription", "Settings_ApprovalDestructiveDescriptionAll",
            "Settings_ApprovalScriptDescription", "Settings_LiveViewDescription", "Settings_UpdatesDescription", "Settings_ExpertRowDescription",
        ];
        foreach (string key in keys)
        {
            Texts("Strings.resx")[key].Length.Should().BeLessThanOrEqualTo(125, key);
            Texts("Strings.fr.resx")[key].Length.Should().BeLessThanOrEqualTo(140, key);
        }
    }

    [Fact]
    public void One_word_is_used_for_the_permission_the_user_gives()
    {
        string[] keys = ["State_ConfirmationNeeded", "Error_confirmation_required", "Error_confirmation_declined", "Approval_CardTitle"];
        foreach (string key in keys)
        {
            Texts("Strings.resx")[key].Should().ContainEquivalentOf("permission", "{0}", key);
            Texts("Strings.fr.resx")[key].Should().ContainEquivalentOf("autorisation", "{0}", key);
        }
    }

    private static Dictionary<string, string> Texts(string file) =>
        XDocument.Load(Path.Combine(FindResources(), file)).Root!.Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static string FindResources()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "src", "BIMproxy.Revit.UI", "Resources");
    }
}
