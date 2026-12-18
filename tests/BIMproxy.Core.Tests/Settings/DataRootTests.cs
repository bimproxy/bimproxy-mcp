// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using BIMproxy.Contracts;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Reports;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Updates;

namespace BIMproxy.Core.Tests.Settings;

// The tests change process environment variables: they run alone, never beside a test that reads a default path.
[CollectionDefinition(nameof(DataRootTests), DisableParallelization = true)]
[Collection(nameof(DataRootTests))]
public sealed class DataRootTests : IDisposable
{
    private static readonly string[] Variables = [BimproxyPaths.DataRootVariable, BimproxySettings.PathVariable];

    private readonly Dictionary<string, string?> _saved = [];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bimproxy-data-root-" + Guid.NewGuid().ToString("N"));

    public DataRootTests()
    {
        foreach (string name in Variables)
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Dispose()
    {
        foreach (KeyValuePair<string, string?> pair in _saved)
        {
            Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Without_the_variable_the_data_folder_is_the_user_one()
    {
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy");

        BimproxyPaths.IsDataRootOverridden.Should().BeFalse();
        BimproxyPaths.DataRoot.Should().Be(expected);
        BimproxySettings.DefaultPath.Should().Be(Path.Combine(expected, "settings.json"));
        DpapiAliasTableProvider.DefaultDirectory.Should().Be(Path.Combine(expected, "privacy"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_variable_keeps_the_user_folder(string value)
    {
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, value);

        BimproxyPaths.IsDataRootOverridden.Should().BeFalse();
        BimproxyPaths.DataRoot.Should().Be(BimproxyPaths.DefaultDataRoot);
    }

    [Fact]
    public void Every_default_path_moves_with_the_variable()
    {
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, _root);

        BimproxyPaths.IsDataRootOverridden.Should().BeTrue();
        BimproxyPaths.DataRoot.Should().Be(_root);
        BimproxySettings.DefaultPath.Should().Be(Path.Combine(_root, "settings.json"));
        UiPreferences.DefaultPath.Should().Be(Path.Combine(_root, "ui.json"));
        DpapiAliasTableProvider.DefaultDirectory.Should().Be(Path.Combine(_root, "privacy"));
        SensitiveDictionary.DefaultUserPath.Should().Be(Path.Combine(_root, "privacy", "dictionary.txt"));
        ReportStore.DefaultDirectory.Should().Be(Path.Combine(_root, "reports"));
        UpdateNoticeState.DefaultPath.Should().Be(Path.Combine(_root, "updates.json"));
    }

    [Fact]
    public void The_moved_data_folder_cannot_be_allowed_for_writes()
    {
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, _root);

        FilesSettings.TryCreate([new AllowedFolder("own", Path.Combine(_root, "audit"), Write: true)], out _, out _).Should().BeFalse();
    }

    [Fact]
    public void The_settings_variable_wins_over_the_data_folder()
    {
        string settings = Path.Combine(_root, "elsewhere", "custom.json");
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, _root);
        Environment.SetEnvironmentVariable(BimproxySettings.PathVariable, settings);

        BimproxySettings.DefaultPath.Should().Be(settings);
        UiPreferences.DefaultPath.Should().Be(Path.Combine(_root, "ui.json"));
    }

    [Fact]
    public void The_legacy_migration_is_skipped_when_the_data_folder_is_moved()
    {
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, _root);

        LegacyMigrationResult result = LegacyDataMigration.Run();

        result.Status.Should().Be(LegacyMigrationStatus.Skipped);
        result.CopiedFiles.Should().Be(0);
        Directory.Exists(_root).Should().BeFalse("nothing is copied into a moved data folder");
    }
}
