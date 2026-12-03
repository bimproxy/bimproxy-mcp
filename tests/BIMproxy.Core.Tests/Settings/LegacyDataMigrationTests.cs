// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Threading.Tasks;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Settings;

public sealed class LegacyDataMigrationTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "bimproxy-migration-" + Guid.NewGuid().ToString("N"));

    private string Legacy => Path.Combine(_base, "old");

    private string Current => Path.Combine(_base, "new");

    public void Dispose()
    {
        if (Directory.Exists(_base))
        {
            Directory.Delete(_base, recursive: true);
        }
    }

    [Fact]
    public void Nothing_to_do_when_the_old_folder_does_not_exist()
    {
        LegacyMigrationResult result = LegacyDataMigration.Run(Legacy, Current);

        result.Status.Should().Be(LegacyMigrationStatus.NoLegacyData);
        Directory.Exists(Current).Should().BeFalse();
    }

    [Fact]
    public void Copies_settings_ui_privacy_and_audit_and_writes_the_marker()
    {
        Write(Legacy, "settings.json", "{\"a\":1}");
        Write(Legacy, "ui.json", "{\"b\":2}");
        Write(Legacy, Path.Combine("privacy", "aliases.bin"), "alias");
        Write(Legacy, Path.Combine("privacy", "nested", "dictionary.txt"), "term");
        Write(Legacy, Path.Combine("audit", "audit.db"), "db");

        LegacyMigrationResult result = LegacyDataMigration.Run(Legacy, Current);

        result.Status.Should().Be(LegacyMigrationStatus.Migrated);
        result.CopiedFiles.Should().Be(5);
        File.ReadAllText(Path.Combine(Current, "settings.json")).Should().Be("{\"a\":1}");
        File.ReadAllText(Path.Combine(Current, "ui.json")).Should().Be("{\"b\":2}");
        File.ReadAllText(Path.Combine(Current, "privacy", "nested", "dictionary.txt")).Should().Be("term");
        File.ReadAllText(Path.Combine(Current, "audit", "audit.db")).Should().Be("db");
        File.Exists(Path.Combine(Current, LegacyDataMigration.MarkerFileName)).Should().BeTrue();
    }

    [Fact]
    public void Skips_the_server_and_logs_folders_and_never_changes_the_old_folder()
    {
        Write(Legacy, "settings.json", "s");
        Write(Legacy, Path.Combine("server", "server.exe"), "exe");
        Write(Legacy, Path.Combine("logs", "server.log"), "log");

        LegacyDataMigration.Run(Legacy, Current).Status.Should().Be(LegacyMigrationStatus.Migrated);

        Directory.Exists(Path.Combine(Current, "server")).Should().BeFalse();
        Directory.Exists(Path.Combine(Current, "logs")).Should().BeFalse();
        File.ReadAllText(Path.Combine(Legacy, "settings.json")).Should().Be("s");
        File.Exists(Path.Combine(Legacy, Path.Combine("server", "server.exe"))).Should().BeTrue();
        File.Exists(Path.Combine(Legacy, Path.Combine("logs", "server.log"))).Should().BeTrue();
    }

    [Fact]
    public void Never_overwrites_an_existing_file()
    {
        Write(Legacy, "settings.json", "old");
        Write(Current, "settings.json", "new");

        LegacyDataMigration.Run(Legacy, Current).Status.Should().Be(LegacyMigrationStatus.Migrated);

        File.ReadAllText(Path.Combine(Current, "settings.json")).Should().Be("new");
    }

    [Fact]
    public void Runs_only_once()
    {
        Write(Legacy, "settings.json", "v1");
        LegacyDataMigration.Run(Legacy, Current).Status.Should().Be(LegacyMigrationStatus.Migrated);
        Write(Legacy, "ui.json", "later");

        LegacyMigrationResult second = LegacyDataMigration.Run(Legacy, Current);

        second.Status.Should().Be(LegacyMigrationStatus.AlreadyMigrated);
        File.Exists(Path.Combine(Current, "ui.json")).Should().BeFalse();
    }

    [Fact]
    public void A_failure_is_reported_with_the_exception_type_only_and_leaves_no_marker()
    {
        Write(Legacy, "settings.json", "s");
        Write(Legacy, Path.Combine("audit", "audit.db"), "db");

        // A file where the target folder must be created makes the copy fail.
        Write(Current, "audit", "blocker");

        LegacyMigrationResult result = LegacyDataMigration.Run(Legacy, Current);

        result.Status.Should().Be(LegacyMigrationStatus.Failed);
        result.Problems.Should().NotBeEmpty().And.OnlyContain(p => !p.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) && !p.Contains(' ', StringComparison.Ordinal));
        File.Exists(Path.Combine(Current, LegacyDataMigration.MarkerFileName)).Should().BeFalse();
        File.ReadAllText(Path.Combine(Current, "settings.json")).Should().Be("s");
    }

    [Fact]
    public async Task Two_starts_at_the_same_time_leave_one_consistent_copy()
    {
        for (int i = 0; i < 20; i++)
        {
            Write(Legacy, Path.Combine("privacy", "f" + i + ".bin"), "x" + i);
        }
        Write(Legacy, "settings.json", "s");

        LegacyMigrationResult[] results = await Task.WhenAll(
            Task.Run(() => LegacyDataMigration.Run(Legacy, Current)),
            Task.Run(() => LegacyDataMigration.Run(Legacy, Current)));

        results.Should().NotContain(r => r.Status == LegacyMigrationStatus.Failed);
        results.Should().ContainSingle(r => r.Status == LegacyMigrationStatus.Migrated);
        Directory.GetFiles(Path.Combine(Current, "privacy")).Should().HaveCount(20);
        File.Exists(Path.Combine(Current, LegacyDataMigration.MarkerFileName)).Should().BeTrue();
    }

    private static void Write(string root, string relative, string content)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
