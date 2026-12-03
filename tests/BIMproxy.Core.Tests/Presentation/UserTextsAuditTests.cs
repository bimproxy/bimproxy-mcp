// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>User-facing texts after the pre-release audit: plain words, one verb, honest warnings, actionable errors.</summary>
public sealed class UserTextsAuditTests
{
    [Fact]
    public void Every_error_code_has_a_text_in_english_and_french()
    {
        string[] codes = typeof(ErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToArray();

        codes.Should().NotBeEmpty();
        foreach (string file in new[] { "Strings.resx", "Strings.fr.resx" })
        {
            string[] keys = Keys(file);
            foreach (string code in codes)
            {
                keys.Should().Contain("Error_" + code, "{0} has a plain-language error text in {1}", code, file);
            }
        }
    }

    [Fact]
    public void One_approval_verb_is_used_everywhere()
    {
        Value("Strings.resx", "Approval_Approve").Should().Be("Allow");
        Value("Strings.fr.resx", "Approval_Approve").Should().Be("Autoriser");
        Value("Strings.resx", "Overlay_Allow").Should().Be("Allow");
        Value("Strings.fr.resx", "Overlay_Allow").Should().Be("Autoriser");
        Value("Strings.resx", "Settings_ExpertModeDescription").Should().Contain("press Allow").And.NotContain("Run");
        Value("Strings.fr.resx", "Settings_ExpertModeDescription").Should().Contain("Autoriser").And.NotContain("Exécuter");
    }

    [Fact]
    public void The_strict_tooltip_describes_what_strict_does_and_no_allow_list()
    {
        string english = Value("Strings.resx", "Privacy_Tooltip_Strict");
        string french = Value("Strings.fr.resx", "Privacy_Tooltip_Strict");

        english.Should().NotContain("allow-list").And.Contain("masked").And.Contain("sheet").And.Contain("views, levels and types");
        french.Should().NotContain("autoris").And.Contain("masqu").And.Contain("feuilles").And.Contain("vues, niveaux et types");
    }

    [Theory]
    [InlineData("Strings.resx", "Settings_ExpertWarningBody", "real project names", "send them to the AI")]
    [InlineData("Strings.fr.resx", "Settings_ExpertWarningBody", "vrais noms", "envoyer à l'IA")]
    [InlineData("Strings.resx", "Settings_ExpertWarningTrustBody", "real project names", "send them to the AI")]
    [InlineData("Strings.fr.resx", "Settings_ExpertWarningTrustBody", "vrais noms", "envoyer à l'IA")]
    [InlineData("Strings.resx", "ScriptApproval_PrivacyWarning", "real project names", "send them to the AI")]
    [InlineData("Strings.fr.resx", "ScriptApproval_PrivacyWarning", "vrais noms", "envoyer à l'IA")]
    public void Scripts_are_said_plainly_to_read_real_names_and_send_them_to_the_ai(string file, string key, string first, string second)
    {
        Value(file, key).Should().Contain(first).And.Contain(second);
    }

    [Theory]
    [InlineData("Strings.resx", "install programs", "full trust")]
    [InlineData("Strings.fr.resx", "installer des programmes", "confiance totale")]
    public void The_files_and_network_option_is_labelled_as_full_access_able_to_install_programs(string file, string label, string trust)
    {
        Value(file, "Settings_ExpertFilesLabel").Should().Contain(label);
        Value(file, "Settings_ExpertFilesDescription").Should().Contain(trust);
        Value(file, "Settings_ExpertWarningFilesBody").Should().Contain(trust);
    }

    [Fact]
    public void Every_permission_step_has_a_title_a_body_and_a_confirm_button_in_both_languages()
    {
        foreach (string file in new[] { "Strings.resx", "Strings.fr.resx" })
        {
            foreach (string kind in new[] { "Trust", "Files", "Programs" })
            {
                foreach (string part in new[] { "Title", "Body", "Confirm" })
                {
                    Value(file, "Settings_ExpertWarning" + kind + part).Should().NotBeNullOrWhiteSpace();
                }
            }
        }
    }

    [Fact]
    public void Lines_of_code_have_a_singular_and_a_plural_text()
    {
        Value("Strings.resx", "Overlay_CodeLines_One").Should().Be("{0} line of code");
        Value("Strings.resx", "Overlay_CodeLines_Many").Should().Be("{0} lines of code");
        Value("Strings.fr.resx", "Overlay_CodeLines_One").Should().Be("{0} ligne de code");
        Value("Strings.fr.resx", "Overlay_CodeLines_Many").Should().Be("{0} lignes de code");
        Keys("Strings.resx").Should().NotContain("Overlay_CodeLines");
    }

    [Fact]
    public void No_jargon_and_no_typographic_apostrophe_or_typo_is_left()
    {
        foreach (string file in new[] { "Strings.resx", "Strings.fr.resx" })
        {
            string text = File.ReadAllText(Path.Combine(FindResources(), file));
            text.Should().NotContain("Circuit breaker").And.NotContain("Upgrade to Destructive").And.NotContain("Disjoncteur");
            text.Should().NotContain("’", "apostrophes are all the straight one");
        }

        Value("Strings.fr.resx", "Settings_ExpertFilesDescription").Should().NotContain("reste reste");
    }

    [Fact]
    public void Status_and_error_texts_give_a_next_step()
    {
        Value("Strings.resx", "Error_revit_unavailable").Should().Contain("check that Revit is open");
        Value("Strings.resx", "Error_script_refused").Should().Contain("rewrite");
        Value("Strings.resx", "Error_expert_mode_off").Should().Contain("turn them on in Settings");
        Value("Strings.resx", "Menu_StateWaiting").Should().Be("Ready, waiting for the AI");
        Value("Strings.fr.resx", "Menu_StateWaiting").Should().Be("Prêt, en attente de l'IA");
        Value("Strings.resx", "Settings_ExpertSigningFailed").Should().Contain("try again");
        Value("Strings.fr.resx", "Settings_ExpertSigningFailed").Should().Contain("réessayez");
    }

    [Fact]
    public void Screen_reader_names_exist_in_both_languages()
    {
        foreach (string file in new[] { "Strings.resx", "Strings.fr.resx" })
        {
            string[] keys = Keys(file);
            keys.Should().Contain(
                ["Automation_ExpandedView", "Automation_ExpertSettings", "Automation_LiveActivity", "Automation_HistoryCalls", "Automation_ImagesSent", "Automation_AiSees", "Automation_RequestJson", "Automation_ResponseJson", "Automation_Selected"]);
        }
    }

    private static string Value(string file, string key) =>
        (string)XDocument.Load(Path.Combine(FindResources(), file)).Root!.Elements("data")
            .Single(e => (string?)e.Attribute("name") == key).Element("value")!;

    private static string[] Keys(string file) =>
        XDocument.Load(Path.Combine(FindResources(), file)).Root!.Elements("data").Select(e => (string)e.Attribute("name")!).ToArray();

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
