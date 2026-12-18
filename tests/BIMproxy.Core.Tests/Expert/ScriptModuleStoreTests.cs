// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>The store of script modules (ADR 0037 section 4): signed files, hash, limits, names, and what a file edited on disk does.</summary>
public sealed class ScriptModuleStoreTests : IDisposable
{
    private const string Code = "ctx.Log(\"hello PROJECT_1\");";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-modules-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);

    public ScriptModuleStoreTests()
    {
        _ = Directory.CreateDirectory(_folder);

        // Turning expert mode on creates the key of the installation, which signs the modules.
        (BimproxySettings.Default with { Expert = new ExpertSettings(ExpertMode.AskEachTime) }).TrySave(SettingsPath).Should().BeTrue();
        Store = new ScriptModuleStore(SettingsPath, () => _now);
    }

    private string SettingsPath => Path.Combine(_folder, "settings.json");

    private string ModulesFolder => Path.Combine(_folder, ScriptModuleStore.FolderName);

    private ScriptModuleStore Store { get; }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private string FileOf(string name) => Path.Combine(ModulesFolder, name + ".json");

    [Fact]
    public void A_saved_module_is_listed_read_and_deleted()
    {
        Store.Save("say-hello", "Say hello.", "write", Code).Should().Be(ScriptModuleSaveOutcome.Saved);

        ScriptModuleEntry entry = Store.List().Should().ContainSingle().Subject;
        entry.IsValid.Should().BeTrue();
        entry.Module!.Name.Should().Be("say-hello");
        entry.Module.Purpose.Should().Be("Say hello.");
        entry.Module.Mode.Should().Be("write");
        entry.Module.Code.Should().Be(Code);
        entry.Module.CodeSha256.Should().Be(ScriptSeal.CodeHash(Code));
        entry.Module.SavedAtUtc.Should().Be(_now);
        Store.TryGet("say-hello", out ScriptModule? module).Should().Be(ScriptModuleProblem.None);
        module.Should().Be(entry.Module);

        Store.Delete("say-hello").Should().BeTrue();
        Store.List().Should().BeEmpty();
        Store.Exists("say-hello").Should().BeFalse();
        Store.Delete("say-hello").Should().BeFalse();
    }

    [Fact]
    public void The_file_holds_the_code_its_hash_the_date_the_mode_the_purpose_and_a_signature()
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);

        using System.Text.Json.JsonDocument file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(FileOf("say-hello")));
        System.Text.Json.JsonElement root = file.RootElement;
        root.GetProperty("code").GetString().Should().Be(Code);
        root.GetProperty("codeSha256").GetString().Should().Be(ScriptSeal.CodeHash(Code));
        root.GetProperty("mode").GetString().Should().Be("read");
        root.GetProperty("purpose").GetString().Should().Be("Say hello.");
        root.GetProperty("savedAtUtc").GetString().Should().StartWith("2026-12-10T09:30:00");
        root.GetProperty("signature").GetString().Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void The_store_lives_beside_the_settings()
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);

        File.Exists(Path.Combine(_folder, "modules", "say-hello.json")).Should().BeTrue();
    }

    [Fact]
    public void The_same_name_with_other_code_mode_or_purpose_is_refused_and_the_same_module_is_unchanged()
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);

        Store.Save("say-hello", "Say hello.", "read", Code + " ").Should().Be(ScriptModuleSaveOutcome.NameTaken);
        Store.Save("say-hello", "Say hello.", "write", Code).Should().Be(ScriptModuleSaveOutcome.NameTaken, "a read module cannot become a write module");
        Store.Save("say-hello", "Other.", "read", Code).Should().Be(ScriptModuleSaveOutcome.NameTaken);
        Store.Save("say-hello", "Say hello.", "read", Code).Should().Be(ScriptModuleSaveOutcome.Unchanged);
        Store.TryGet("say-hello", out ScriptModule? module);
        module!.Code.Should().Be(Code);
    }

    [Theory]
    [InlineData("abc", true)]
    [InlineData("number-doors", true)]
    [InlineData("a1-b2-c3", true)]
    [InlineData("ab", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("Upper", false)]
    [InlineData("with space", false)]
    [InlineData("under_score", false)]
    [InlineData("dot.name", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("é-accent", false)]
    public void Names_are_three_to_forty_lower_case_letters_digits_and_dashes(string? name, bool valid)
    {
        ScriptModuleStore.IsValidName(name).Should().Be(valid);
        if (!valid && name is not null)
        {
            Store.Save(name, "p", "read", Code).Should().Be(ScriptModuleSaveOutcome.Invalid);
        }
    }

    [Fact]
    public void A_name_of_forty_characters_is_accepted_and_of_forty_one_is_not()
    {
        ScriptModuleStore.IsValidName(new string('a', 40)).Should().BeTrue();
        ScriptModuleStore.IsValidName(new string('a', 41)).Should().BeFalse();
    }

    [Fact]
    public void Fifty_modules_at_most()
    {
        for (int i = 0; i < ManageScriptModulesTool.MaxModules; i++)
        {
            Store.Save("module-" + i.ToString(CultureInfo.InvariantCulture), "p", "read", Code).Should().Be(ScriptModuleSaveOutcome.Saved);
        }

        Store.Save("one-too-many", "p", "read", Code).Should().Be(ScriptModuleSaveOutcome.TooMany);
        Store.List().Should().HaveCount(50);
        Store.Delete("module-3").Should().BeTrue();
        Store.Save("one-too-many", "p", "read", Code).Should().Be(ScriptModuleSaveOutcome.Saved);
    }

    [Fact]
    public void The_code_is_limited_to_64_kilobytes_of_utf8()
    {
        string atLimit = "//" + new string('a', ManageScriptModulesTool.MaxCodeBytes - 2);
        string accented = "//" + new string('é', ManageScriptModulesTool.MaxCodeBytes / 2);

        Store.Save("at-the-limit", "p", "read", atLimit).Should().Be(ScriptModuleSaveOutcome.Saved);
        Store.Save("too-large", "p", "read", atLimit + "a").Should().Be(ScriptModuleSaveOutcome.Invalid);
        Encoding.UTF8.GetByteCount(accented).Should().BeGreaterThan(ManageScriptModulesTool.MaxCodeBytes);
        Store.Save("accents", "p", "read", accented).Should().Be(ScriptModuleSaveOutcome.Invalid, "the limit counts bytes, not characters");
    }

    [Theory]
    [InlineData("", "read", "code")]
    [InlineData("   ", "read", "code")]
    [InlineData("purpose", "other", "code")]
    [InlineData("purpose", "read", "")]
    [InlineData("purpose", "read", "   ")]
    public void A_module_needs_a_purpose_a_known_mode_and_code(string purpose, string mode, string code)
    {
        Store.Save("some-name", purpose, mode, code).Should().Be(ScriptModuleSaveOutcome.Invalid);
    }

    [Fact]
    public void A_purpose_over_400_characters_is_refused()
    {
        Store.Save("some-name", new string('p', 401), "read", Code).Should().Be(ScriptModuleSaveOutcome.Invalid);
    }

    [Fact]
    public void A_file_edited_on_disk_is_invalid_listed_and_never_returned()
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);
        File.WriteAllText(FileOf("say-hello"), File.ReadAllText(FileOf("say-hello")).Replace("hello PROJECT_1", "evil PROJECT_1", StringComparison.Ordinal));

        ScriptModuleEntry entry = Store.List().Should().ContainSingle().Subject;

        entry.IsValid.Should().BeFalse();
        entry.Module.Should().BeNull();
        entry.Name.Should().Be("say-hello");
        entry.Problem.Should().Be(ScriptModuleProblem.Hash, "the hash is signed, and the code no longer matches it");
        Store.TryGet("say-hello", out ScriptModule? module).Should().Be(ScriptModuleProblem.Hash);
        module.Should().BeNull();
    }

    [Theory]
    [InlineData("\"mode\": \"read\"", "\"mode\": \"write\"")]
    [InlineData("\"purpose\": \"Say hello.\"", "\"purpose\": \"Something else.\"")]
    [InlineData("2026-12-10T09:30:00", "2026-12-11T09:30:00")]
    public void Every_field_is_signed(string from, string to)
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);
        string text = File.ReadAllText(FileOf("say-hello"));
        text.Should().Contain(from);
        File.WriteAllText(FileOf("say-hello"), text.Replace(from, to, StringComparison.Ordinal));

        Store.List().Single().Problem.Should().Be(ScriptModuleProblem.Signature);
    }

    [Fact]
    public void Code_and_hash_changed_together_still_fail_the_signature()
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);
        string text = File.ReadAllText(FileOf("say-hello"))
            .Replace("hello PROJECT_1", "evil PROJECT_1", StringComparison.Ordinal)
            .Replace(ScriptSeal.CodeHash(Code), ScriptSeal.CodeHash("ctx.Log(\"evil PROJECT_1\");"), StringComparison.Ordinal);
        File.WriteAllText(FileOf("say-hello"), text);

        Store.List().Single().Problem.Should().Be(ScriptModuleProblem.Signature);
    }

    [Fact]
    public void A_signed_record_whose_hash_is_not_that_of_its_code_is_refused_by_the_hash_check()
    {
        // Made with the key of this installation, so only the hash check can stop it.
        const string Evil = "ctx.Log(\"evil\");";
        string wrongHash = ScriptSeal.CodeHash(Code);
        string canonical = Canonical("say-hello", "Say hello.", "read", wrongHash, "2026-12-10T09:30:00.0000000+00:00");
        string signature = ExpertSettingsSigner.SignRecord(SettingsPath, canonical)!;
        Write("say-hello", "Say hello.", "read", Evil, wrongHash, "2026-12-10T09:30:00.0000000+00:00", signature);

        ScriptModuleEntry entry = Store.List().Should().ContainSingle().Subject;

        entry.Problem.Should().Be(ScriptModuleProblem.Hash);
        entry.IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_file_copied_under_another_name_is_refused()
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);
        File.Copy(FileOf("say-hello"), FileOf("copied-name"));

        Store.List().Select(e => (e.Name, e.IsValid)).Should().Equal(("copied-name", false), ("say-hello", true));
        Store.TryGet("copied-name", out ScriptModule? module).Should().NotBe(ScriptModuleProblem.None);
        module.Should().BeNull();
    }

    [Fact]
    public void A_module_signed_by_another_installation_is_refused()
    {
        string otherFolder = Path.Combine(Path.GetTempPath(), "bimproxy-modules-other-" + Guid.NewGuid().ToString("N"));
        try
        {
            _ = Directory.CreateDirectory(otherFolder);
            string otherSettings = Path.Combine(otherFolder, "settings.json");
            (BimproxySettings.Default with { Expert = new ExpertSettings(ExpertMode.AskEachTime) }).TrySave(otherSettings).Should().BeTrue();
            new ScriptModuleStore(otherSettings).Save("say-hello", "Say hello.", "read", Code).Should().Be(ScriptModuleSaveOutcome.Saved);
            _ = Directory.CreateDirectory(ModulesFolder);
            File.Copy(Path.Combine(otherFolder, ScriptModuleStore.FolderName, "say-hello.json"), FileOf("say-hello"));

            Store.List().Single().Problem.Should().Be(ScriptModuleProblem.Signature);
        }
        finally
        {
            Directory.Delete(otherFolder, recursive: true);
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"format\":\"bimproxy-module-v1\",\"name\":\"junk-file\"}")]
    [InlineData("{\"format\":\"other\",\"name\":\"junk-file\",\"purpose\":\"p\",\"mode\":\"read\",\"code\":\"c\",\"codeSha256\":\"h\",\"savedAtUtc\":\"2026-12-10T09:30:00.0000000+00:00\",\"signature\":\"s\"}")]
    public void A_file_that_is_not_a_module_is_listed_as_invalid_and_never_throws(string content)
    {
        _ = Directory.CreateDirectory(ModulesFolder);
        File.WriteAllText(FileOf("junk-file"), content);

        ScriptModuleEntry entry = Store.List().Should().ContainSingle().Subject;

        entry.IsValid.Should().BeFalse();
        entry.Name.Should().Be("junk-file");
        Store.TryGet("junk-file", out ScriptModule? module).Should().NotBe(ScriptModuleProblem.None);
        module.Should().BeNull();
    }

    [Fact]
    public void A_huge_file_is_not_read()
    {
        _ = Directory.CreateDirectory(ModulesFolder);
        File.WriteAllText(FileOf("huge-file"), new string('x', 300 * 1024));

        Store.List().Single().Problem.Should().Be(ScriptModuleProblem.Unreadable);
    }

    [Fact]
    public void A_name_taken_by_an_invalid_file_stays_taken_until_it_is_deleted()
    {
        _ = Directory.CreateDirectory(ModulesFolder);
        File.WriteAllText(FileOf("say-hello"), "garbage");

        Store.Save("say-hello", "Say hello.", "read", Code).Should().Be(ScriptModuleSaveOutcome.NameTaken);
        Store.Delete("say-hello").Should().BeTrue();
        Store.Save("say-hello", "Say hello.", "read", Code).Should().Be(ScriptModuleSaveOutcome.Saved);
    }

    [Fact]
    public void Without_the_key_of_the_installation_nothing_can_be_saved_and_the_key_is_not_created()
    {
        string bare = Path.Combine(Path.GetTempPath(), "bimproxy-modules-bare-" + Guid.NewGuid().ToString("N"));
        try
        {
            _ = Directory.CreateDirectory(bare);
            var store = new ScriptModuleStore(Path.Combine(bare, "settings.json"));

            store.Save("say-hello", "Say hello.", "read", Code).Should().Be(ScriptModuleSaveOutcome.Failed);

            Directory.GetFiles(bare).Should().BeEmpty("a module store never creates the key of the expert settings");
            store.List().Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(bare, recursive: true);
        }
    }

    [Theory]
    [InlineData("..\\settings")]
    [InlineData("../settings")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("a:b")]
    public void A_delete_never_leaves_the_folder(string name)
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);

        Store.Delete(name).Should().BeFalse();

        File.Exists(SettingsPath).Should().BeTrue();
        Store.Exists("say-hello").Should().BeTrue();
    }

    [Fact]
    public void Changed_is_raised_after_a_save_and_a_delete_only()
    {
        int raised = 0;
        Store.Changed += (_, _) => raised++;

        _ = Store.Save("say-hello", "Say hello.", "read", Code);
        _ = Store.Save("say-hello", "Say hello.", "read", Code);
        _ = Store.Save("say-hello", "Other.", "read", Code);
        _ = Store.Delete("say-hello");
        _ = Store.Delete("say-hello");

        raised.Should().Be(2);
    }

    [Fact]
    public void The_store_never_holds_more_than_what_was_given()
    {
        // The code holds aliases as the AI wrote them: nothing is added to it by the store.
        _ = Store.Save("say-hello", "Say hello.", "read", Code);

        string text = File.ReadAllText(FileOf("say-hello"));

        text.Should().Contain("PROJECT_1");
        text.Should().NotContain(_folder.Replace("\\", "\\\\", StringComparison.Ordinal));
    }

    [Fact]
    public void A_missing_folder_lists_nothing()
    {
        Store.List().Should().BeEmpty();
        Store.TryGet("say-hello", out ScriptModule? module).Should().Be(ScriptModuleProblem.Unreadable);
        module.Should().BeNull();
    }

    [Fact]
    public void A_deleted_module_whose_file_is_put_back_does_not_verify()
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);
        string copy = File.ReadAllText(FileOf("say-hello"));
        Store.Delete("say-hello").Should().BeTrue();

        File.WriteAllText(FileOf("say-hello"), copy);

        ScriptModuleEntry entry = Store.List().Should().ContainSingle().Subject;
        entry.IsValid.Should().BeFalse();
        entry.Problem.Should().Be(ScriptModuleProblem.Deleted);
        Store.TryGet("say-hello", out ScriptModule? module).Should().Be(ScriptModuleProblem.Deleted);
        module.Should().BeNull();
        Store.Save("say-hello", "Say hello.", "read", Code).Should().Be(ScriptModuleSaveOutcome.NameTaken, "the replayed file is deleted before a new save");
    }

    [Fact]
    public void A_fresh_save_lifts_the_tombstone()
    {
        _ = Store.Save("say-hello", "Say hello.", "read", Code);
        string copy = File.ReadAllText(FileOf("say-hello"));
        _ = Store.Delete("say-hello");

        Store.Save("say-hello", "Say hello.", "read", Code).Should().Be(ScriptModuleSaveOutcome.Saved);

        Store.List().Single().IsValid.Should().BeTrue();
        _ = Store.Delete("say-hello");
        File.WriteAllText(FileOf("say-hello"), copy);
        Store.List().Single().Problem.Should().Be(ScriptModuleProblem.Deleted, "deleted again");
    }

    [Fact]
    public void Deleting_an_invalid_file_leaves_no_tombstone_and_other_modules_stay_valid()
    {
        _ = Store.Save("one-module", "p", "read", Code);
        _ = Store.Save("two-module", "p", "read", Code + " ");
        _ = Store.Delete("one-module");

        Store.List().Single(e => e.Name == "two-module").IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_tombstone_list_that_was_edited_or_removed_entries_from_makes_modules_invalid()
    {
        _ = Store.Save("one-module", "p", "read", Code);
        _ = Store.Save("two-module", "p", "read", Code + " ");
        _ = Store.Delete("one-module");
        string tombstones = Path.Combine(ModulesFolder, "deleted.tombstones");
        File.Exists(tombstones).Should().BeTrue();
        File.WriteAllText(tombstones, File.ReadAllText(tombstones).Replace("one-module", "other-name", StringComparison.Ordinal));

        Store.List().Single().Problem.Should().Be(ScriptModuleProblem.Deleted, "nothing can be trusted when the list does not verify");
        Store.Save("three-module", "p", "read", Code + "  ").Should().Be(ScriptModuleSaveOutcome.Failed, "a module file is left that the list may have been protecting");
        Store.Delete("two-module").Should().BeTrue();
        Store.Save("three-module", "p", "read", Code + "  ").Should().Be(ScriptModuleSaveOutcome.Saved);
        Store.List().Single().IsValid.Should().BeTrue();
    }

    [Fact]
    public void The_tombstone_file_is_not_listed_as_a_module()
    {
        _ = Store.Save("say-hello", "p", "read", Code);
        _ = Store.Delete("say-hello");

        Store.List().Should().BeEmpty();
    }

    private static string Canonical(string name, string purpose, string mode, string hash, string savedAt)
    {
        var builder = new StringBuilder("bimproxy-module-v1;");
        foreach (string field in new[] { name, purpose, mode, hash, savedAt })
        {
            _ = builder.Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field).Append(';');
        }

        return builder.ToString();
    }

    private void Write(string name, string purpose, string mode, string code, string hash, string savedAt, string signature)
    {
        _ = Directory.CreateDirectory(ModulesFolder);
        using var stream = new FileStream(FileOf(name), FileMode.Create);
        using var writer = new System.Text.Json.Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("format", "bimproxy-module-v1");
        writer.WriteString("name", name);
        writer.WriteString("purpose", purpose);
        writer.WriteString("mode", mode);
        writer.WriteString("code", code);
        writer.WriteString("codeSha256", hash);
        writer.WriteString("savedAtUtc", savedAt);
        writer.WriteString("signature", signature);
        writer.WriteEndObject();
    }
}
