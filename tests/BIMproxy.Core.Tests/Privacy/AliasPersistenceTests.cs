// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text;
using System.Threading;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class AliasPersistenceTests : IDisposable
{
    private const string Key = "0f8fad5bd9cb469fa16570867728950e";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-aliases-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private DpapiAliasTableProvider NewProvider(TimeSpan? delay = null) =>
        new(_folder, NullLogger<DpapiAliasTableProvider>.Instance, delay ?? TimeSpan.FromMilliseconds(50));

    [Fact]
    public void Export_and_import_keep_aliases_and_counters()
    {
        var table = new AliasTable();
        string project = table.GetOrAdd("Canary Tower", Aliases.Project);
        string person = table.GetOrAdd("Jean Canari", Aliases.Person);

        AliasTable copy = AliasTable.Import(table.Export());

        copy.GetOrAdd("CANARY TOWER", Aliases.Project).Should().Be(project);
        copy.GetOrAdd("jean canari", Aliases.Person).Should().Be(person);
        copy.GetOrAdd("Second Project", Aliases.Project).Should().Be("PROJECT_2");
    }

    [Fact]
    public void Import_skips_malformed_and_conflicting_entries()
    {
        AliasTable table = AliasTable.Import(
        [
            new AliasEntry("PROJECT_1", "Canary Tower"),
            new AliasEntry("NOT AN ALIAS", "x"),
            new AliasEntry("PROJECT_2", "canary tower"),
            new AliasEntry("PERSON_1", "  "),
        ]);

        table.Export().Should().Equal(new AliasEntry("PROJECT_1", "Canary Tower"));
    }

    [Fact]
    public void Aliases_are_stable_after_reload_and_the_file_is_encrypted()
    {
        using (DpapiAliasTableProvider provider = NewProvider())
        {
            AliasTable table = provider.GetTable(Key);
            table.GetOrAdd("Canary Client SA", Aliases.Client).Should().Be("CLIENT_1");
            table.GetOrAdd("Canary Tower", Aliases.Project).Should().Be("PROJECT_1");
        }

        string path = Path.Combine(_folder, Key + ".bin");
        File.Exists(path).Should().BeTrue();
        byte[] bytes = File.ReadAllBytes(path);
        Encoding.UTF8.GetString(bytes).Should().NotContain("Canary").And.NotContain("PROJECT_1");
        Encoding.Unicode.GetString(bytes).Should().NotContain("Canary");

        using DpapiAliasTableProvider reloaded = NewProvider();
        AliasTable again = reloaded.GetTable(Key);
        again.GetOrAdd("canary tower", Aliases.Project).Should().Be("PROJECT_1");
        again.GetOrAdd("Canary Client SA", Aliases.Client).Should().Be("CLIENT_1");
        again.GetOrAdd("Other", Aliases.Project).Should().Be("PROJECT_2");
    }

    [Fact]
    public void Changes_are_saved_after_the_debounce_delay_without_flush()
    {
        using DpapiAliasTableProvider provider = NewProvider(TimeSpan.FromSeconds(1));
        AliasTable table = provider.GetTable(Key);
        string path = Path.Combine(_folder, Key + ".bin");

        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        _ = table.GetOrAdd("Jean Canari", Aliases.Person);
        File.Exists(path).Should().BeFalse("the save is debounced");

        SpinWait.SpinUntil(() => File.Exists(path), TimeSpan.FromSeconds(5)).Should().BeTrue();
        SpinWait.SpinUntil(() => ReloadCount() == 2, TimeSpan.FromSeconds(5)).Should().BeTrue();
    }

    private int ReloadCount()
    {
        using DpapiAliasTableProvider fresh = NewProvider();
        return fresh.GetTable(Key).Count;
    }

    [Fact]
    public void Corrupt_file_starts_a_new_table_and_is_kept_aside()
    {
        Directory.CreateDirectory(_folder);
        string path = Path.Combine(_folder, Key + ".bin");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);

        using DpapiAliasTableProvider provider = NewProvider();
        AliasTable table = provider.GetTable(Key);

        table.Count.Should().Be(0);
        File.Exists(path + ".corrupt").Should().BeTrue();
        table.GetOrAdd("Canary Tower", Aliases.Project).Should().Be("PROJECT_1");
    }

    [Fact]
    public void Purge_deletes_the_table()
    {
        using DpapiAliasTableProvider provider = NewProvider();
        _ = provider.GetTable(Key).GetOrAdd("Canary Tower", Aliases.Project);
        provider.Flush();
        string path = Path.Combine(_folder, Key + ".bin");
        File.Exists(path).Should().BeTrue();

        provider.Purge(Key);

        File.Exists(path).Should().BeFalse();
        provider.GetTable(Key).Count.Should().Be(0);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a\\b")]
    [InlineData("")]
    public void Rejects_project_keys_that_are_not_safe_file_names(string key)
    {
        using DpapiAliasTableProvider provider = NewProvider();
        Action act = () => provider.GetTable(key);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Each_project_gets_its_own_table_through_the_filter_factory()
    {
        using DpapiAliasTableProvider provider = NewProvider();
        var factory = new EgressFilterFactory(PrivacyLevel.Protected, provider);
        _ = provider.GetTable(Key).GetOrAdd("Canary Tower", Aliases.Project);

        string first = Render(factory.ForProject(Key), "L01 Canary Tower");
        string other = Render(factory.ForProject("1111111111111111aaaaaaaaaaaaaaaa"), "L01 Canary Tower");
        string none = Render(factory.ForProject(null), "L01 Canary Tower");

        first.Should().Contain("L01 PROJECT_1").And.NotContain("Canary");
        other.Should().Contain("L01 Canary Tower");
        none.Should().Contain("L01 Canary Tower");
    }

    private static string Render(EgressFilter filter, string levelName)
    {
        var response = new ToolResponse<Page<LevelInfo>>(
            new Page<LevelInfo>([new LevelInfo(new ElementRef(1, "u"), new ModelText(levelName, false, DataClass.Technical), 0, true)], 1, null),
            null,
            null,
            UnitsInfo.MetresProject,
            ListLevelsTool.Descriptor.UntrustedFields,
            []);
        return filter.Success(response, ContractsJsonContext.Default.ToolResponsePageLevelInfo).Content[0].Text!;
    }

    [Theory]
    [InlineData("", PrivacyLevel.Protected, true)]
    [InlineData("{}", PrivacyLevel.Protected, false)]
    [InlineData("{\"privacyLevel\":\"strict\"}", PrivacyLevel.Strict, false)]
    [InlineData("{\"PrivacyLevel\":\" Protected \"}", PrivacyLevel.Protected, false)]
    [InlineData("{\"privacyLevel\":\"open\"}", PrivacyLevel.Protected, true)]
    [InlineData("{\"privacyLevel\":\"open\",\"openConfirmed\":true}", PrivacyLevel.Open, false)]
    [InlineData("{\"privacyLevel\":\"none\"}", PrivacyLevel.Protected, true)]
    [InlineData("{not json", PrivacyLevel.Protected, true)]
    [InlineData("{\"privacyLevel\":3}", PrivacyLevel.Protected, true)]
    public void Settings_parsing_defaults_to_protected(string json, PrivacyLevel expected, bool warns)
    {
        BimproxySettings settings = BimproxySettings.Parse(json, out string? warning);

        settings.PrivacyLevel.Should().Be(expected);
        (warning is not null).Should().Be(warns);
    }

    [Fact]
    public void Missing_settings_file_gives_defaults()
    {
        BimproxySettings.Load(Path.Combine(_folder, "missing.json"), out string? warning).Should().Be(BimproxySettings.Default);
        warning.Should().BeNull();
    }
}
