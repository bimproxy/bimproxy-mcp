// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Core.Tests.Settings;

/// <summary>The privacy level selector of the Settings page: the rules of the choice, the settings it writes and the audit entry (ADR 0016).</summary>
public sealed class PrivacyLevelSelectorTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-privacy-selector-" + Guid.NewGuid().ToString("N"));

    public PrivacyLevelSelectorTests()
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

    private string SettingsPath => Path.Combine(_folder, "settings.json");

    private BimproxySettingsStore NewStore(PrivacyLevel running = PrivacyLevel.Protected) =>
        new(BimproxySettings.Default with { PrivacyLevel = running }, SettingsPath);

    private string File_() => File.ReadAllText(SettingsPath);

    [Fact]
    public void Protected_is_the_default_and_nothing_is_pending()
    {
        var choice = new PrivacyLevelChoice(NewStore(), PrivacyLevel.Protected);

        choice.Running.Should().Be(PrivacyLevel.Protected);
        choice.Requested.Should().Be(PrivacyLevel.Protected);
        choice.IsChangePending.Should().BeFalse();
        choice.OpenConfirmationPending.Should().BeFalse();
    }

    [Theory]
    [InlineData("strict", PrivacyLevel.Strict)]
    [InlineData("protected", PrivacyLevel.Protected)]
    public void Protected_and_strict_are_one_click_and_persist_through_the_settings(string name, PrivacyLevel expected)
    {
        BimproxySettingsStore store = NewStore(expected == PrivacyLevel.Strict ? PrivacyLevel.Protected : PrivacyLevel.Strict);
        var choice = new PrivacyLevelChoice(store, store.Current.PrivacyLevel);

        choice.Choose(name).Should().Be(PrivacyChoiceOutcome.Applied);

        choice.Requested.Should().Be(expected);
        choice.OpenConfirmationPending.Should().BeFalse();
        BimproxySettings.Load(SettingsPath, out string? warning).PrivacyLevel.Should().Be(expected);
        warning.Should().BeNull();
        File_().Should().NotContain("openConfirmed");
    }

    [Fact]
    public void Open_writes_nothing_until_the_user_confirms()
    {
        BimproxySettingsStore store = NewStore();
        var choice = new PrivacyLevelChoice(store, PrivacyLevel.Protected);

        choice.Choose("open").Should().Be(PrivacyChoiceOutcome.NeedsConfirmation);

        choice.OpenConfirmationPending.Should().BeTrue();
        choice.Requested.Should().Be(PrivacyLevel.Protected);
        File.Exists(SettingsPath).Should().BeFalse("nothing is written before the confirmation");
    }

    [Fact]
    public void Confirming_open_sets_the_level_and_open_confirmed_and_leaving_open_clears_it()
    {
        BimproxySettingsStore store = NewStore();
        var choice = new PrivacyLevelChoice(store, PrivacyLevel.Protected);
        _ = choice.Choose("open");

        choice.Confirm().Should().Be(PrivacyChoiceOutcome.Applied);

        choice.OpenConfirmationPending.Should().BeFalse();
        choice.Requested.Should().Be(PrivacyLevel.Open);
        File_().Should().Contain("\"privacyLevel\": \"open\"").And.Contain("\"openConfirmed\": true");
        BimproxySettings.Load(SettingsPath, out _).PrivacyLevel.Should().Be(PrivacyLevel.Open);

        choice.Choose("strict").Should().Be(PrivacyChoiceOutcome.Applied);

        File_().Should().Contain("\"privacyLevel\": \"strict\"").And.NotContain("openConfirmed");
    }

    [Fact]
    public void Cancelling_open_or_choosing_another_level_writes_nothing_for_open()
    {
        BimproxySettingsStore store = NewStore();
        var choice = new PrivacyLevelChoice(store, PrivacyLevel.Protected);
        _ = choice.Choose("open");

        choice.Cancel();

        choice.OpenConfirmationPending.Should().BeFalse();
        choice.Confirm().Should().Be(PrivacyChoiceOutcome.Unchanged, "there is nothing to confirm any more");
        choice.Requested.Should().Be(PrivacyLevel.Protected);

        _ = choice.Choose("open");
        _ = choice.Choose("strict");
        choice.OpenConfirmationPending.Should().BeFalse();
        choice.Requested.Should().Be(PrivacyLevel.Strict);
    }

    [Fact]
    public void A_change_applies_at_the_next_start_and_the_running_level_never_moves()
    {
        BimproxySettingsStore store = NewStore();
        var choice = new PrivacyLevelChoice(store, PrivacyLevel.Protected);

        _ = choice.Choose("strict");

        choice.Running.Should().Be(PrivacyLevel.Protected);
        store.Current.PrivacyLevel.Should().Be(PrivacyLevel.Protected, "the egress filters of a session never change level");
        choice.IsChangePending.Should().BeTrue();
        choice.Requested.Should().Be(PrivacyLevel.Strict);
    }

    [Fact]
    public void Another_settings_change_keeps_the_level_the_user_chose()
    {
        BimproxySettingsStore store = NewStore();
        _ = store.RequestPrivacyLevel(PrivacyLevel.Strict);

        _ = store.UpdateLiveViewEnabled(false);
        _ = store.UpdateThresholds(WriteThresholds_());

        BimproxySettings.Load(SettingsPath, out _).PrivacyLevel.Should().Be(PrivacyLevel.Strict, "a later save must not put the running level back");
        store.Current.PrivacyLevel.Should().Be(PrivacyLevel.Protected);
    }

    [Fact]
    public void A_level_that_cannot_be_written_changes_nothing()
    {
        string blocked = Path.Combine(_folder, "file-in-the-way");
        File.WriteAllText(blocked, "x");
        var store = new BimproxySettingsStore(BimproxySettings.Default, Path.Combine(blocked, "settings.json"));
        var choice = new PrivacyLevelChoice(store, PrivacyLevel.Protected);
        int raised = 0;
        store.PrivacyLevelChanged += (_, _) => raised++;

        choice.Choose("strict").Should().Be(PrivacyChoiceOutcome.SaveFailed);

        choice.Requested.Should().Be(PrivacyLevel.Protected);
        raised.Should().Be(0, "a change that was not saved is not audited");
    }

    [Fact]
    public void A_change_is_reported_with_the_windows_user_and_becomes_an_audit_entry()
    {
        BimproxySettingsStore store = NewStore();
        PrivacyLevelChange? seen = null;
        store.PrivacyLevelChanged += (_, change) => seen = change;

        _ = store.RequestPrivacyLevel(PrivacyLevel.Strict);

        seen.Should().NotBeNull();
        seen!.From.Should().Be(PrivacyLevel.Protected);
        seen.To.Should().Be(PrivacyLevel.Strict);
        seen.WindowsUser.Should().Be(Environment.UserName);

        AuditEntry entry = PrivacyLevelAuditEntry.Build(seen, "session-1", PrivacyLevel.Protected);
        entry.Tool.Should().Be("privacy_level");
        entry.Timestamp.Should().Be(seen.At);
        entry.ArgumentsJson.Should().Contain("\"from\":\"protected\"").And.Contain("\"to\":\"strict\"").And.Contain("\"user\":");
        entry.ResponseJson.Should().Be(entry.ArgumentsJson);
        entry.IsError.Should().BeFalse();
        entry.PrivacyLevel.Should().Be("protected", "the entry carries the level the session runs with");
    }

    [Fact]
    public void Choosing_the_level_that_is_already_chosen_is_not_a_change()
    {
        BimproxySettingsStore store = NewStore();
        int raised = 0;
        store.PrivacyLevelChanged += (_, _) => raised++;
        var choice = new PrivacyLevelChoice(store, PrivacyLevel.Protected);

        choice.Choose("protected").Should().Be(PrivacyChoiceOutcome.Unchanged);
        choice.Choose("nonsense").Should().Be(PrivacyChoiceOutcome.Unchanged);

        raised.Should().Be(0);
    }

    [Fact]
    public void The_self_protection_puts_back_both_the_running_and_the_chosen_level()
    {
        BimproxySettingsStore store = NewStore();
        _ = store.RequestPrivacyLevel(PrivacyLevel.Strict);

        // A script changed the level to apply at the next start: the snapshot restores it.
        _ = store.RequestPrivacyLevel(PrivacyLevel.Protected);
        _ = store.RestoreRequestedPrivacyLevel(PrivacyLevel.Strict);

        store.RequestedPrivacyLevel.Should().Be(PrivacyLevel.Strict);
        BimproxySettings.Load(SettingsPath, out _).PrivacyLevel.Should().Be(PrivacyLevel.Strict);
    }

    [Fact]
    public void Only_the_panel_and_the_self_protection_choose_the_level()
    {
        string root = FindRoot();
        string[] allowed =
        [
            Path.Combine("src", "BIMproxy.Core", "Settings", "BimproxySettings.cs"),
            Path.Combine("src", "BIMproxy.Revit.UI", "ViewModels", "PrivacyLevelChoice.cs"),
            Path.Combine("src", "BIMproxy.Revit", "Expert", "ExecuteCsharpHandler.cs"),
        ];

        string[] offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\b(RequestPrivacyLevel|RestoreRequestedPrivacyLevel|RestorePrivacyLevel)\s*\("))
            .Where(f => !allowed.Any(a => f.EndsWith(a, StringComparison.OrdinalIgnoreCase)))
            .Where(f => !f.EndsWith(Path.Combine("Dev", "CanaryInventoryDevMethod.cs"), StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f))
            .ToArray();

        offenders.Should().BeEmpty("no tool and no AI can change the privacy level: only the user in the panel (ADR 0016)");
    }

    private static BIMproxy.Core.Writes.WriteThresholds WriteThresholds_() => BIMproxy.Core.Writes.WriteThresholds.Default;

    private static string FindRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "BIMproxy.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("Repository root not found.");
    }
}
