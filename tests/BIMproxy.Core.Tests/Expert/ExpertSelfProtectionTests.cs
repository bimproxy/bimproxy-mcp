// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>The signed expert section, the grant bound to the code, and the free-text filter of script results (ADR 0027, security review).</summary>
public sealed class ExpertSelfProtectionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-expert-sig-" + Guid.NewGuid().ToString("N"));

    public ExpertSelfProtectionTests()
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

    private static BimproxySettings On() =>
        BimproxySettings.Default with { Expert = new ExpertSettings(ExpertMode.AskEachTime, allowFilesAndNetwork: true, allowPrograms: false, DialogAnswerMode.WithMyRules, [new DialogRule("a*", "ok")]) };

    [Fact]
    public void A_section_signed_by_this_installation_is_read_back()
    {
        On().TrySave(SettingsPath).Should().BeTrue();

        BimproxySettings read = BimproxySettings.Load(SettingsPath, out string? warning);

        warning.Should().BeNull();
        read.EffectiveExpert.Mode.Should().Be(ExpertMode.AskEachTime);
        File.Exists(Path.Combine(_folder, ExpertSettingsSigner.KeyFileName)).Should().BeTrue();
        File.ReadAllText(SettingsPath).Should().Contain("signature");
    }

    [Theory]
    [InlineData("\"mode\": \"ask\"", "\"mode\": \"trust\"")]
    [InlineData("\"allowPrograms\": false", "\"allowPrograms\": true")]
    [InlineData("\"dialogAnswers\": \"rules\"", "\"dialogAnswers\": \"ai\"")]
    public void An_edit_of_the_signed_section_resets_expert_mode_to_off_with_every_sub_option_off(string from, string to)
    {
        On().TrySave(SettingsPath).Should().BeTrue();
        string text = File.ReadAllText(SettingsPath);
        text.Should().Contain(from);
        File.WriteAllText(SettingsPath, text.Replace(from, to, StringComparison.Ordinal));

        BimproxySettings read = BimproxySettings.Load(SettingsPath, out string? warning);

        read.EffectiveExpert.Equals(ExpertSettings.Default).Should().BeTrue();
        warning.Should().Contain("not signed");
    }

    [Fact]
    public void An_unsigned_section_is_not_trusted()
    {
        File.WriteAllText(SettingsPath, "{\"expert\":{\"mode\":\"trust\",\"allowPrograms\":true}}");

        BimproxySettings read = BimproxySettings.Load(SettingsPath, out _);

        read.EffectiveExpert.Mode.Should().Be(ExpertMode.Off);
        read.EffectiveExpert.AllowPrograms.Should().BeFalse();
    }

    [Fact]
    public void A_section_signed_with_another_key_is_not_trusted()
    {
        On().TrySave(SettingsPath).Should().BeTrue();
        File.Delete(Path.Combine(_folder, ExpertSettingsSigner.KeyFileName));
        _ = ExpertSettingsSigner.Sign(Path.Combine(_folder, "other", "settings.json"), ExpertSettings.Default);

        BimproxySettings.Load(SettingsPath, out _).EffectiveExpert.Mode.Should().Be(ExpertMode.Off);
    }

    [Fact]
    public void A_grant_is_bound_to_the_hash_of_the_sealed_code()
    {
        var machine = new ApprovalStateMachine();
        string hash = ScriptSeal.CodeHash("ctx.Log(1);");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        machine.Submit(new PendingApproval("a1", "call-1", "execute_csharp", "s", 0, 0, 0, false, "script", null, now, now.AddMinutes(2)) { CodeHash = hash });
        _ = machine.Decide("a1", approved: true);

        machine.TryConsumeGrant("call-1", "execute_csharp", ScriptSeal.CodeHash("ctx.Log(2);")).Should().BeFalse("another code");
        machine.TryConsumeGrant("call-1", "execute_csharp").Should().BeFalse("no code hash at all");
        machine.TryConsumeGrant("call-1", "execute_csharp", hash).Should().BeTrue();
        machine.TryConsumeGrant("call-1", "execute_csharp", hash).Should().BeFalse("single use");
    }

    [Fact]
    public void A_grant_of_another_tool_never_covers_a_script()
    {
        var machine = new ApprovalStateMachine();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        machine.Submit(new PendingApproval("a1", "call-1", "create_level", "s", 1, 0, 0, true, "write", null, now, now.AddMinutes(2)));
        _ = machine.Decide("a1", approved: true);

        machine.TryConsumeGrant("call-1", "execute_csharp", ScriptSeal.CodeHash("x")).Should().BeFalse();
        machine.TryConsumeGrant("call-1", "create_level").Should().BeTrue();
    }

    [Fact]
    public void The_free_text_filter_replaces_known_values_and_masks_everything_in_strict()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Tour Canari", Aliases.Project);

        new EgressFilter(PrivacyLevel.Protected, table).FilterFreeText("Client of Tour Canari").Should().Be("Client of PROJECT_1");
        new EgressFilter(PrivacyLevel.Strict, table).FilterFreeText("12").Should().StartWith("[MASKED:FreeText:");
    }

    [Fact]
    public void Local_paths_of_an_exception_message_are_masked()
    {
        EgressFilter.MaskLocalPaths(@"Cannot open C:\Users\Jean\Projet X\model.rvt now").Should().NotContain("Jean").And.Contain("[MASKED:FilePath:");
    }

    [Fact]
    public void A_local_path_in_a_script_result_is_masked_before_the_free_text_filter()
    {
        string filtered = new EgressFilter(PrivacyLevel.Protected, new AliasTable()).FilterFreeText(@"saved to C:\Users\Jean\Projet X\model.rvt");

        filtered.Should().NotContain("Jean").And.Contain("[MASKED:FilePath:");
    }

    [Fact]
    public void The_signature_does_not_survive_moving_text_from_one_field_to_another()
    {
        string a = ExpertSettingsSigner.Sign(SettingsPath, ExpertSettings.Default.WithRules([new DialogRule("ab", "ok"), new DialogRule("c", "no")]))!;
        string b = ExpertSettingsSigner.Sign(SettingsPath, ExpertSettings.Default.WithRules([new DialogRule("a", "ok"), new DialogRule("bc", "no")]))!;
        string c = ExpertSettingsSigner.Sign(SettingsPath, ExpertSettings.Default.WithRules([new DialogRule("ab", "ok"), new DialogRule("c", "no")]))!;

        a.Should().NotBe(b);
        HmacOf(a).Should().NotBe(HmacOf(b));
        HmacOf(a).Should().NotBe(HmacOf(c), "the counter is signed too, and the third signature has the third counter");
        CounterOf(a).Should().BeLessThan(CounterOf(c));
    }

    [Fact]
    public void Signing_the_same_settings_again_keeps_the_counter_and_another_choice_takes_the_next_one()
    {
        ExpertSettings on = ExpertSettings.Default.WithMode(ExpertMode.AskEachTime);

        string first = ExpertSettingsSigner.Sign(SettingsPath, on)!;
        string again = ExpertSettingsSigner.Sign(SettingsPath, on)!;
        string other = ExpertSettingsSigner.Sign(SettingsPath, on.WithMode(ExpertMode.TrustUntilRevitCloses))!;

        again.Should().Be(first);
        CounterOf(other).Should().Be(CounterOf(first) + 1);
        ExpertSettingsSigner.Verify(SettingsPath, on.WithMode(ExpertMode.TrustUntilRevitCloses), other).Should().BeTrue();
    }

    [Fact]
    public void An_old_signed_section_put_back_later_is_refused_the_counter_only_goes_up()
    {
        // The user first allows everything (trust + programs), later narrows it down to "ask" with nothing allowed; the old file is copied back.
        BimproxySettings permissive = BimproxySettings.Default with { Expert = new ExpertSettings(ExpertMode.TrustUntilRevitCloses, allowFilesAndNetwork: true, allowPrograms: true, DialogAnswerMode.Never, []) };
        BimproxySettings narrow = BimproxySettings.Default with { Expert = ExpertSettings.Default.WithMode(ExpertMode.AskEachTime) };
        permissive.TrySave(SettingsPath).Should().BeTrue();
        string oldFile = File.ReadAllText(SettingsPath);
        narrow.TrySave(SettingsPath).Should().BeTrue();
        BimproxySettings.Load(SettingsPath, out _).EffectiveExpert.Mode.Should().Be(ExpertMode.AskEachTime);

        File.WriteAllText(SettingsPath, oldFile);
        BimproxySettings replayed = BimproxySettings.Load(SettingsPath, out string? warning);

        replayed.EffectiveExpert.Equals(ExpertSettings.Default).Should().BeTrue("the replayed section carries a lower counter");
        warning.Should().Contain("not signed");
    }

    [Fact]
    public void An_old_permissive_section_put_back_after_expert_mode_was_turned_off_is_refused()
    {
        BimproxySettings permissive = BimproxySettings.Default with { Expert = new ExpertSettings(ExpertMode.TrustUntilRevitCloses, allowFilesAndNetwork: true, allowPrograms: true, DialogAnswerMode.Never, []) };
        permissive.TrySave(SettingsPath).Should().BeTrue();
        string oldFile = File.ReadAllText(SettingsPath);
        BimproxySettings.Load(SettingsPath, out _).EffectiveExpert.Mode.Should().Be(ExpertMode.TrustUntilRevitCloses);

        BimproxySettings.Default.TrySave(SettingsPath).Should().BeTrue();
        File.ReadAllText(SettingsPath).Should().NotContain("signature");

        File.WriteAllText(SettingsPath, oldFile);
        BimproxySettings replayed = BimproxySettings.Load(SettingsPath, out string? warning);

        replayed.EffectiveExpert.Equals(ExpertSettings.Default).Should().BeTrue("turning expert mode off advanced the counter");
        warning.Should().Contain("not signed");
    }

    [Fact]
    public void Saving_default_settings_without_any_key_creates_no_key()
    {
        BimproxySettings.Default.TrySave(SettingsPath).Should().BeTrue();

        File.Exists(Path.Combine(_folder, ExpertSettingsSigner.KeyFileName)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_missing_or_corrupt_counter_makes_the_old_section_untrusted_and_the_next_signature_rotates_the_key(bool corrupt)
    {
        ExpertSettings on = ExpertSettings.Default.WithMode(ExpertMode.AskEachTime);
        string oldSignature = ExpertSettingsSigner.Sign(SettingsPath, on)!;
        string keyPath = Path.Combine(_folder, ExpertSettingsSigner.KeyFileName);
        string counterPath = Path.Combine(_folder, ExpertSettingsSigner.CounterFileName);
        byte[] oldKey = File.ReadAllBytes(keyPath);
        if (corrupt)
        {
            File.WriteAllBytes(counterPath, [1, 2, 3, 4]);
        }
        else
        {
            File.Delete(counterPath);
        }

        ExpertSettingsSigner.Verify(SettingsPath, on, oldSignature).Should().BeFalse("the counter cannot be read");

        string? fresh = ExpertSettingsSigner.Sign(SettingsPath, on.WithMode(ExpertMode.TrustUntilRevitCloses));

        fresh.Should().NotBeNull("the key is rotated instead of locking expert mode");
        File.ReadAllBytes(keyPath).Should().NotEqual(oldKey);
        CounterOf(fresh!).Should().Be(1);
        ExpertSettingsSigner.Verify(SettingsPath, on, oldSignature).Should().BeFalse("signed with the old key");
        ExpertSettingsSigner.Verify(SettingsPath, on.WithMode(ExpertMode.TrustUntilRevitCloses), fresh).Should().BeTrue();
    }

    [Fact]
    public void A_legacy_key_without_a_counter_file_is_rotated_by_the_first_signature_and_by_revoke()
    {
        File.WriteAllBytes(Path.Combine(_folder, ExpertSettingsSigner.KeyFileName), System.Security.Cryptography.ProtectedData.Protect(new byte[32], null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        ExpertSettings on = ExpertSettings.Default.WithMode(ExpertMode.AskEachTime);

        ExpertSettingsSigner.Revoke(SettingsPath).Should().BeTrue();
        File.Exists(Path.Combine(_folder, ExpertSettingsSigner.CounterFileName)).Should().BeTrue();
        string signature = ExpertSettingsSigner.Sign(SettingsPath, on)!;

        CounterOf(signature).Should().Be(2, "revoke signed the default content as 1");
        ExpertSettingsSigner.Verify(SettingsPath, on, signature).Should().BeTrue();
    }

    [Fact]
    public void A_signature_without_a_counter_or_with_another_counter_is_refused()
    {
        ExpertSettings on = ExpertSettings.Default.WithMode(ExpertMode.AskEachTime);
        string signature = ExpertSettingsSigner.Sign(SettingsPath, on)!;
        string hmac = HmacOf(signature);

        ExpertSettingsSigner.Verify(SettingsPath, on, signature).Should().BeTrue();
        ExpertSettingsSigner.Verify(SettingsPath, on, hmac).Should().BeFalse("the old format has no counter");
        ExpertSettingsSigner.Verify(SettingsPath, on, "9." + hmac).Should().BeFalse("the counter is part of what is signed");
        ExpertSettingsSigner.Verify(SettingsPath, on, "0." + hmac).Should().BeFalse();
        ExpertSettingsSigner.Verify(SettingsPath, on, "-1." + hmac).Should().BeFalse();
    }

    [Fact]
    public void The_privacy_level_a_script_changed_can_be_put_back_by_the_self_protection()
    {
        var store = new BimproxySettingsStore(BimproxySettings.Default with { PrivacyLevel = PrivacyLevel.Open }, SettingsPath);

        store.RestorePrivacyLevel(PrivacyLevel.Strict).Should().BeTrue();

        store.Current.PrivacyLevel.Should().Be(PrivacyLevel.Strict);
        BimproxySettings.Load(SettingsPath, out _).PrivacyLevel.Should().Be(PrivacyLevel.Strict);
        store.RestorePrivacyLevel(PrivacyLevel.Strict).Should().BeTrue("nothing to change");
    }

    private static string HmacOf(string signature) => signature.Split('.')[1];

    private static long CounterOf(string signature) => long.Parse(signature.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("a\nb", "ok")]
    [InlineData("a\tb", "ok")]
    [InlineData("a\u0000b", "ok")]
    [InlineData("pattern", "o\rk")]
    public void A_rule_with_a_control_character_is_invalid(string pattern, string button)
    {
        ExpertSettings.IsValidRule(new DialogRule(pattern, button)).Should().BeFalse();
        ExpertSettings.Default.WithRules([new DialogRule(pattern, button)]).Sanitized().DialogRules.Should().BeEmpty();
    }

    [Fact]
    public void When_the_section_cannot_be_signed_expert_mode_stays_off_and_the_user_is_told()
    {
        string blocker = Path.Combine(_folder, "blocker");
        File.WriteAllText(blocker, "a file where a folder is needed");
        var store = new BimproxySettingsStore(BimproxySettings.Default, Path.Combine(blocker, "settings.json"));
        int failures = 0;
        store.ExpertSigningFailed += (_, _) => failures++;

        bool updated = store.UpdateExpert(ExpertSettings.Default.WithMode(ExpertMode.AskEachTime));

        updated.Should().BeFalse();
        failures.Should().Be(1);
        store.Current.EffectiveExpert.Mode.Should().Be(ExpertMode.Off);
    }
}
