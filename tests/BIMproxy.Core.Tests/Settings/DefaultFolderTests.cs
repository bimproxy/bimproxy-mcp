// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Settings;

public sealed class DefaultFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bimproxy-default-folder-" + Guid.NewGuid().ToString("N"));

    public DefaultFolderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string SettingsPath => Path.Combine(_root, "settings.json");

    private string Documents => Path.Combine(_root, "Documents");

    [Fact]
    public void First_run_gets_the_default_folder_and_creates_it()
    {
        var store = new BimproxySettingsStore(BimproxySettings.Default, SettingsPath);

        store.EnsureDefaultFolder(Documents).Should().BeTrue();

        AllowedFolder folder = store.Current.EffectiveFiles.Folders.Should().ContainSingle().Subject;
        folder.Alias.Should().Be("BIMproxy");
        folder.Path.Should().Be(Path.Combine(Documents, "BIMproxy"));
        folder.Write.Should().BeTrue();
        Directory.Exists(folder.Path).Should().BeTrue();
    }

    [Fact]
    public void A_user_who_removed_the_default_folder_does_not_get_it_back_even_after_a_restart()
    {
        var store = new BimproxySettingsStore(BimproxySettings.Default, SettingsPath);
        _ = store.EnsureDefaultFolder(Documents);
        _ = store.UpdateFiles(FilesSettings.Empty);

        store.EnsureDefaultFolder(Documents).Should().BeFalse();

        BimproxySettings reloaded = BimproxySettings.Load(SettingsPath, out _);
        var restarted = new BimproxySettingsStore(reloaded, SettingsPath);
        restarted.EnsureDefaultFolder(Documents).Should().BeFalse();
        restarted.Current.EffectiveFiles.Folders.Should().BeEmpty();
    }

    [Fact]
    public void Existing_settings_with_folders_are_untouched()
    {
        string mine = Path.Combine(_root, "Mine");
        FilesSettings.TryCreate([new AllowedFolder("mine", mine, Write: false)], out FilesSettings? files, out _).Should().BeTrue();
        var store = new BimproxySettingsStore(BimproxySettings.Default with { Files = files }, SettingsPath);

        store.EnsureDefaultFolder(Documents).Should().BeFalse();

        store.Current.EffectiveFiles.Folders.Should().ContainSingle().Which.Should().Be(new AllowedFolder("mine", mine, false));
        Directory.Exists(Path.Combine(Documents, "BIMproxy")).Should().BeFalse();
        // Removing it later does not bring the default folder back.
        _ = store.UpdateFiles(FilesSettings.Empty);
        store.EnsureDefaultFolder(Documents).Should().BeFalse();
    }

    [Fact]
    public void Settings_files_without_the_flag_still_load()
    {
        BimproxySettings settings = BimproxySettings.Parse("{ \"privacyLevel\": \"protected\" }", out _);
        settings.DefaultFolderOffered.Should().BeFalse();
    }

    [Theory]
    [InlineData(@"C:\Work\My Families", "folder")]
    [InlineData(@"C:\Work\Exports\", "Exports")]
    [InlineData(@"C:\Work\EXPORTS", "EXPORTS")]
    [InlineData(@"C:\Work\Familles", "Familles")]
    [InlineData(@"C:\Work\BIMproxy", "BIMproxy")]
    [InlineData(@"C:\Clients\Dupont-Tour-A", "folder")]
    [InlineData(@"D:\", "folder")]
    [InlineData(@"C:\é\", "folder")]
    public void Alias_is_the_folder_name_only_when_it_is_a_generic_word(string path, string expected) =>
        FilesSettings.DeriveAlias(path, []).Should().Be(expected);

    [Fact]
    public void Folders_with_a_private_name_get_numbered_neutral_aliases()
    {
        string first = FilesSettings.DeriveAlias(@"C:\Clients\Dupont", []);
        string second = FilesSettings.DeriveAlias(@"C:\Clients\Martin", [first]);
        string third = FilesSettings.DeriveAlias(@"C:\Clients\Durand", [first, second]);

        new[] { first, second, third }.Should().Equal("folder", "folder2", "folder3");
    }

    [Fact]
    public void Alias_is_made_unique_and_stays_valid()
    {
        string alias = FilesSettings.DeriveAlias(@"C:\a\Exports", ["exports", "Exports2"]);
        alias.Should().Be("Exports3");
        FilesSettings.IsValidAlias(alias).Should().BeTrue();
        FilesSettings.IsValidAlias(FilesSettings.DeriveAlias(@"C:\" + new string('x', 80), Enumerable.Empty<string>())).Should().BeTrue();
    }
}
