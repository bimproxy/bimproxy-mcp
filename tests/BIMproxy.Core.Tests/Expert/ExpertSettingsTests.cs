// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>The expert section of the settings (ADR 0027 §1): everything off by default, only the user's file turns anything on, a bad value never does.</summary>
public sealed class ExpertSettingsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-expert-" + Guid.NewGuid().ToString("N"));

    public ExpertSettingsTests()
    {
        _ = Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void Everything_is_off_by_default()
    {
        ExpertSettings expert = BimproxySettings.Default.EffectiveExpert;

        expert.Mode.Should().Be(ExpertMode.Off);
        expert.ScriptsEnabled.Should().BeFalse();
        expert.AllowFilesAndNetwork.Should().BeFalse();
        expert.AllowPrograms.Should().BeFalse();
        expert.DialogAnswers.Should().Be(DialogAnswerMode.Never);
        expert.DialogRules.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"privacyLevel\":\"protected\"}")]
    [InlineData("{\"expert\":{}}")]
    [InlineData("not json at all")]
    public void A_file_without_an_expert_section_or_a_damaged_file_means_everything_off(string json)
    {
        BimproxySettings settings = BimproxySettings.Parse(json, out _);

        settings.EffectiveExpert.Equals(ExpertSettings.Default).Should().BeTrue();
    }

    [Theory]
    [InlineData("ask", ExpertMode.AskEachTime)]
    [InlineData("trust", ExpertMode.TrustUntilRevitCloses)]
    [InlineData("off", ExpertMode.Off)]
    [InlineData("ASK", ExpertMode.AskEachTime)]
    public void The_modes_are_read(string value, ExpertMode expected)
    {
        BimproxySettings settings = BimproxySettings.Parse("{\"expert\":{\"mode\":\"" + value + "\"}}", out string? warning);

        settings.EffectiveExpert.Mode.Should().Be(expected);
        warning.Should().BeNull();
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("always")]
    [InlineData("true")]
    [InlineData("")]
    public void An_unknown_mode_never_turns_scripts_on_and_says_so(string value)
    {
        BimproxySettings settings = BimproxySettings.Parse("{\"expert\":{\"mode\":\"" + value + "\"}}", out string? warning);

        settings.EffectiveExpert.Mode.Should().Be(ExpertMode.Off);
        if (value.Length > 0)
        {
            warning.Should().Contain("expert.mode");
        }
    }

    [Fact]
    public void An_unknown_dialog_mode_never_answers_dialogs()
    {
        BimproxySettings settings = BimproxySettings.Parse("{\"expert\":{\"dialogAnswers\":\"everything\"}}", out string? warning);

        settings.EffectiveExpert.DialogAnswers.Should().Be(DialogAnswerMode.Never);
        warning.Should().Contain("expert.dialogAnswers");
    }

    [Fact]
    public void The_whole_section_is_saved_and_read_back()
    {
        string path = Path.Combine(_folder, "settings.json");
        var expert = new ExpertSettings(
            ExpertMode.TrustUntilRevitCloses,
            allowFilesAndNetwork: true,
            allowPrograms: false,
            DialogAnswerMode.AsTheAiDecides,
            [new DialogRule("Dialog_Revit_Missing*", "ok"), new DialogRule("save changes", "no")]);
        var settings = BimproxySettings.Default with { Expert = expert };

        settings.TrySave(path).Should().BeTrue();
        BimproxySettings read = BimproxySettings.Load(path, out string? warning);

        warning.Should().BeNull();
        read.EffectiveExpert.Equals(expert).Should().BeTrue();
    }

    [Fact]
    public void The_default_expert_section_is_not_written_so_old_files_keep_their_shape()
    {
        string path = Path.Combine(_folder, "settings.json");

        BimproxySettings.Default.TrySave(path).Should().BeTrue();

        File.ReadAllText(path).Should().NotContain("expert");
    }

    [Fact]
    public void Invalid_rules_are_dropped_and_the_rest_is_kept()
    {
        const string json = """
            { "expert": { "dialogAnswers": "rules", "dialogRules": [
              { "pattern": "ok one", "button": "ok" },
              { "pattern": "", "button": "ok" },
              { "pattern": "bad button", "button": "explode" },
              { "pattern": "ok two", "button": "YES" }
            ] } }
            """;

        BimproxySettings settings = BimproxySettings.Parse(json, out string? warning);

        settings.EffectiveExpert.DialogRules.Select(r => (r.Pattern, r.Button)).Should().Equal(("ok one", "ok"), ("ok two", "yes"));
        warning.Should().Contain("dialogRules");
    }

    [Fact]
    public void The_store_persists_a_change_and_tells_the_auditor_what_changed()
    {
        string path = Path.Combine(_folder, "settings.json");
        var store = new BimproxySettingsStore(BimproxySettings.Default, path);
        var changes = new List<ExpertSettingsChange>();
        store.ExpertChanged += (_, change) => changes.Add(change);

        bool saved = store.UpdateExpert(ExpertSettings.Default.WithMode(ExpertMode.AskEachTime).WithPermissions(allowFilesAndNetwork: true, allowPrograms: false));

        saved.Should().BeTrue();
        changes.Should().ContainSingle();
        ExpertSettings.Describe(changes[0].Before, changes[0].After).Should().Be("mode Off -> AskEachTime; allowFilesAndNetwork False -> True");
        BimproxySettings.Load(path, out _).EffectiveExpert.Mode.Should().Be(ExpertMode.AskEachTime);
    }

    [Fact]
    public void An_update_that_changes_nothing_is_not_reported()
    {
        var store = new BimproxySettingsStore(BimproxySettings.Default, Path.Combine(_folder, "settings.json"));
        int raised = 0;
        store.ExpertChanged += (_, _) => raised++;

        _ = store.UpdateExpert(ExpertSettings.Default);

        raised.Should().Be(0);
    }

    [Fact]
    public void The_store_drops_invalid_rules()
    {
        var store = new BimproxySettingsStore(BimproxySettings.Default, Path.Combine(_folder, "settings.json"));

        _ = store.UpdateExpert(ExpertSettings.Default.WithRules([new DialogRule("good", "ok"), new DialogRule("", "ok"), new DialogRule("bad", "nothing")]));

        store.Current.EffectiveExpert.DialogRules.Should().ContainSingle().Which.Pattern.Should().Be("good");
    }
}
