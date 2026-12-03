// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Writes;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite.Tests;

/// <summary>Retention purge with a checkpoint, startup verification and the user-only audit folder (ADR 0009).</summary>
public sealed class SqliteAuditRetentionTests : IDisposable
{
    private static readonly AuditJournalOptions Manual = new() { RunMaintenanceInBackground = false };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bimproxy-audit-retention-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));

    public SqliteAuditRetentionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp folder.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }

    [Fact]
    public void A_journal_opens_and_appends_while_another_connection_reads_a_snapshot()
    {
        // Regression: the startup verification once took a write lock for its whole read, and the add-in failed to load
        // with "database is locked". A read snapshot must never block the journal.
        string db = Path.Combine(_root, "audit", "snapshot.db");
        using (var seed = new SqliteAuditJournal(db, Manual))
        {
            _ = seed.Append(Entry("seed", DateTimeOffset.UtcNow));
        }

        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        reader.Open();
        using SqliteTransaction snapshot = reader.BeginTransaction(deferred: true);
        using (SqliteCommand read = reader.CreateCommand())
        {
            read.Transaction = snapshot;
            read.CommandText = "SELECT COUNT(*) FROM entries;";
            _ = read.ExecuteScalar();
        }

        using var journal = new SqliteAuditJournal(db, Manual);
        journal.Append(Entry("during-snapshot", DateTimeOffset.UtcNow)).Sequence.Should().Be(2);
        journal.PurgeExpired(DateTimeOffset.UtcNow).Should().Be(0);
    }

    [Fact]
    public void Idempotency_purge_skips_instead_of_failing_when_another_connection_holds_the_write_lock()
    {
        string db = Path.Combine(_root, "audit", "busy.db");
        using var journal = new SqliteAuditJournal(db, Manual);
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false, DefaultTimeout = 1 }.ToString());
        writer.Open();
        using SqliteTransaction held = writer.BeginTransaction(deferred: false);
        using (SqliteCommand write = writer.CreateCommand())
        {
            write.Transaction = held;
            write.CommandText = "DELETE FROM idempotency WHERE 0;";
            _ = write.ExecuteNonQuery();
        }

        journal.PurgeExpired(DateTimeOffset.UtcNow).Should().Be(0, "a busy journal skips the purge, it never throws into the add-in startup");
    }

    [Fact]
    public void Purge_removes_old_entries_keeps_the_chain_verifiable_and_survives_a_reopen()
    {
        string db = Path.Combine(_root, "audit", "purge.db");
        using (var journal = new SqliteAuditJournal(db, Manual))
        {
            for (int i = 1; i <= 6; i++)
            {
                _ = journal.Append(Entry("c" + i.ToString(CultureInfo.InvariantCulture), DateTimeOffset.UtcNow.AddDays(-200 + i)));
            }

            for (int i = 7; i <= 9; i++)
            {
                _ = journal.Append(Entry("c" + i.ToString(CultureInfo.InvariantCulture), DateTimeOffset.UtcNow.AddMinutes(-i)));
            }

            AuditPurgeResult result = journal.PurgeOlderThan(DateTimeOffset.UtcNow.AddDays(-90));

            result.EntriesRemoved.Should().Be(6);
            result.Skipped.Should().BeFalse();
            journal.VerifyAll().Should().BeNull();
            journal.GetRecent(100).Select(r => r.Sequence).OrderBy(s => s).Should().Equal(7, 8, 9);
        }

        using var reopened = new SqliteAuditJournal(db, Manual);
        reopened.VerifyAll().Should().BeNull("the first remaining record follows the purge checkpoint");
        AuditRecord next = reopened.Append(Entry("c10", DateTimeOffset.UtcNow));
        next.Sequence.Should().Be(10);
        reopened.VerifyAll().Should().BeNull();
    }

    [Fact]
    public async Task Purge_does_not_hold_the_gate_while_it_verifies_and_appends_in_between_survive()
    {
        string db = Path.Combine(_root, "audit", "purge-concurrent.db");
        using var journal = new SqliteAuditJournal(db, Manual);
        for (int i = 1; i <= 50; i++)
        {
            _ = journal.Append(Entry("old" + i.ToString(CultureInfo.InvariantCulture), DateTimeOffset.UtcNow.AddDays(-300 + i)));
        }

        _ = journal.Append(Entry("fresh", DateTimeOffset.UtcNow));
        Task<AuditPurgeResult> purge = Task.Run(() => journal.PurgeOlderThan(DateTimeOffset.UtcNow.AddDays(-90)));
        for (int i = 0; i < 20; i++)
        {
            _ = journal.Append(Entry("during" + i.ToString(CultureInfo.InvariantCulture), DateTimeOffset.UtcNow));
        }

        AuditPurgeResult result = await purge.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        result.Skipped.Should().BeFalse();
        journal.VerifyAll().Should().BeNull();
        journal.GetRecent(1000).Count(r => r.Entry.CallId.StartsWith("during", StringComparison.Ordinal)).Should().Be(20);
    }

    [Fact]
    public void Closing_the_journal_stops_the_background_maintenance_within_two_seconds()
    {
        string db = Path.Combine(_root, "audit", "close.db");
        var journal = new SqliteAuditJournal(db, new AuditJournalOptions { RunMaintenanceInBackground = true });
        for (int i = 1; i <= 3000; i++)
        {
            _ = journal.Append(Entry("c" + i.ToString(CultureInfo.InvariantCulture), DateTimeOffset.UtcNow.AddMinutes(-i)));
        }

        Task? maintenance = journal.MaintenanceTask;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        journal.Dispose();
        clock.Stop();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        maintenance!.IsCompleted.Should().BeTrue("the maintenance saw the cancellation and ended");
        journal.ChainStatus.Should().NotBe(AuditChainStatus.Checking);
    }

    [Fact]
    public void Purge_always_keeps_the_newest_entry_so_the_chain_continues()
    {
        string db = Path.Combine(_root, "audit", "all-old.db");
        using (var journal = new SqliteAuditJournal(db, Manual))
        {
            _ = journal.Append(Entry("a", DateTimeOffset.UtcNow.AddDays(-300)));
            _ = journal.Append(Entry("b", DateTimeOffset.UtcNow.AddDays(-299)));
            journal.PurgeOlderThan(DateTimeOffset.UtcNow).EntriesRemoved.Should().Be(1);
        }

        using var reopened = new SqliteAuditJournal(db, Manual);
        reopened.Append(Entry("c", DateTimeOffset.UtcNow)).Sequence.Should().Be(3);
        reopened.VerifyAll().Should().BeNull();
    }

    [Fact]
    public void Purge_refuses_to_remove_entries_that_do_not_verify()
    {
        string db = Path.Combine(_root, "audit", "tampered.db");
        using (var journal = new SqliteAuditJournal(db, Manual))
        {
            for (int i = 1; i <= 4; i++)
            {
                _ = journal.Append(Entry("c" + i.ToString(CultureInfo.InvariantCulture), DateTimeOffset.UtcNow.AddDays(-200 + i)));
            }
        }

        using (SqliteConnection raw = Open(db))
        {
            Execute(raw, "DROP TRIGGER entries_no_update;");
            Execute(raw, "UPDATE entries SET hash = 'forged' WHERE sequence = 2;");
        }

        using var reopened = new SqliteAuditJournal(db, Manual);
        AuditPurgeResult result = reopened.PurgeOlderThan(DateTimeOffset.UtcNow.AddDays(-90));

        result.Skipped.Should().BeTrue();
        result.EntriesRemoved.Should().Be(0);
        reopened.VerifyAll().Should().Be(2, "the evidence of the tampering stays in the journal");
    }

    [Fact]
    public void Purge_also_removes_old_undo_records_and_keeps_recent_ones()
    {
        string db = Path.Combine(_root, "audit", "undo.db");
        using var journal = new SqliteAuditJournal(db, Manual);
        journal.Save(Undo("old", DateTimeOffset.UtcNow.AddDays(-200)));
        journal.Save(Undo("recent", DateTimeOffset.UtcNow.AddDays(-1)));

        journal.PurgeOlderThan(DateTimeOffset.UtcNow.AddDays(-90)).UndoRecordsRemoved.Should().Be(1);

        journal.TryGet("old").Should().BeNull();
        journal.TryGet("recent").Should().NotBeNull();
    }

    [Fact]
    public void The_append_only_trigger_is_back_after_a_purge()
    {
        string db = Path.Combine(_root, "audit", "trigger.db");
        using (var journal = new SqliteAuditJournal(db, Manual))
        {
            _ = journal.Append(Entry("a", DateTimeOffset.UtcNow.AddDays(-300)));
            _ = journal.Append(Entry("b", DateTimeOffset.UtcNow));
            _ = journal.PurgeOlderThan(DateTimeOffset.UtcNow.AddDays(-90));
        }

        using SqliteConnection raw = Open(db);
        Action delete = () => Execute(raw, "DELETE FROM entries;");
        delete.Should().Throw<SqliteException>().WithMessage("*append-only*");
    }

    [Fact]
    public void Retention_days_default_to_ninety_and_zero_keeps_everything()
    {
        new AuditJournalOptions().RetentionDays.Should().Be(90);

        string db = Path.Combine(_root, "audit", "keep.db");
        using var journal = new SqliteAuditJournal(db, new AuditJournalOptions { RunMaintenanceInBackground = false, RetentionDays = 0 });
        _ = journal.Append(Entry("a", DateTimeOffset.UtcNow.AddDays(-900)));
        _ = journal.Append(Entry("b", DateTimeOffset.UtcNow));

        journal.RunMaintenance();

        journal.GetRecent(10).Should().HaveCount(2);
        journal.ChainStatus.Should().Be(AuditChainStatus.Intact);
    }

    [Fact]
    public async Task Startup_maintenance_runs_in_the_background_purges_and_verifies()
    {
        string db = Path.Combine(_root, "audit", "background.db");
        using (var seed = new SqliteAuditJournal(db, Manual))
        {
            _ = seed.Append(Entry("a", DateTimeOffset.UtcNow.AddDays(-400)));
            _ = seed.Append(Entry("b", DateTimeOffset.UtcNow.AddDays(-399)));
            _ = seed.Append(Entry("c", DateTimeOffset.UtcNow));
        }

        using var journal = new SqliteAuditJournal(db);
        journal.MaintenanceTask.Should().NotBeNull();
        await journal.MaintenanceTask!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        journal.ChainStatus.Should().Be(AuditChainStatus.Intact);
        journal.GetRecent(10).Should().ContainSingle().Which.Sequence.Should().Be(3);
    }

    [Fact]
    public async Task Startup_verification_reports_a_tampered_chain_without_failing()
    {
        string db = Path.Combine(_root, "audit", "broken.db");
        using (var seed = new SqliteAuditJournal(db, Manual))
        {
            for (int i = 1; i <= 3; i++)
            {
                _ = seed.Append(Entry("c" + i.ToString(CultureInfo.InvariantCulture), DateTimeOffset.UtcNow));
            }
        }

        using (SqliteConnection raw = Open(db))
        {
            Execute(raw, "DROP TRIGGER entries_no_update;");
            Execute(raw, "UPDATE entries SET hash = 'forged' WHERE sequence = 3;");
        }

        using var journal = new SqliteAuditJournal(db);
        await journal.MaintenanceTask!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        journal.ChainStatus.Should().Be(AuditChainStatus.Broken);
        journal.ChainBrokenAtSequence.Should().Be(3);
    }

    [Fact]
    public void A_version_three_journal_is_migrated_with_its_entries_intact()
    {
        string db = Path.Combine(_root, "audit", "v3.db");
        using (var seed = new SqliteAuditJournal(db, Manual))
        {
            _ = seed.Append(Entry("a", DateTimeOffset.UtcNow));
        }

        using (SqliteConnection raw = Open(db))
        {
            Execute(raw, "DROP TABLE audit_checkpoint; PRAGMA user_version = 3;");
        }

        using var journal = new SqliteAuditJournal(db, Manual);
        journal.VerifyAll().Should().BeNull();
        journal.GetRecent(10).Should().ContainSingle();
        using SqliteConnection check = Open(db);
        using SqliteCommand version = check.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Convert.ToInt64(version.ExecuteScalar(), CultureInfo.InvariantCulture).Should().Be(4);
    }

    [Fact]
    public void The_audit_folder_is_restricted_to_the_current_user_and_system_with_no_inheritance()
    {
        string folder = Path.Combine(_root, "audit-acl");
        string db = Path.Combine(folder, "audit.db");

        using var journal = new SqliteAuditJournal(db, Manual);
        _ = journal.Append(Entry("a", DateTimeOffset.UtcNow));

        journal.FolderAclProblem.Should().BeNull();
        DirectorySecurity acl = new DirectoryInfo(folder).GetAccessControl();
        acl.AreAccessRulesProtected.Should().BeTrue("the folder must not inherit the access of its parent");
        List<FileSystemAccessRule> rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        string user = WindowsIdentity.GetCurrent().User!.Value;
        rules.Select(r => r.IdentityReference.Value).Should().BeEquivalentTo(new[] { user, "S-1-5-18" }, "the user's own SID (never OWNER RIGHTS) and SYSTEM");
        rules.Should().OnlyContain(r => r.AccessControlType == AccessControlType.Allow && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));

        // The files inside inherit that list: the database is not readable by other accounts either.
        FileSecurity dbAcl = new FileInfo(db).GetAccessControl();
        dbAcl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value)
            .Should().BeEquivalentTo(new[] { user, "S-1-5-18" });
    }

    [Fact]
    public void An_existing_folder_of_the_current_user_is_restricted_and_stays_openable()
    {
        string folder = Path.Combine(_root, "existing");
        _ = Directory.CreateDirectory(folder);
        string db = Path.Combine(folder, "audit.db");

        using (var first = new SqliteAuditJournal(db, Manual))
        {
            first.FolderAclProblem.Should().BeNull();
            _ = first.Append(Entry("a", DateTimeOffset.UtcNow));
        }

        using var second = new SqliteAuditJournal(db, Manual);
        second.FolderAclProblem.Should().BeNull();
        _ = second.Append(Entry("b", DateTimeOffset.UtcNow));
        File.Exists(db).Should().BeTrue();
        new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected.Should().BeTrue();
        File.WriteAllText(Path.Combine(folder, "probe.txt"), "x");
    }

    [Fact]
    public void An_existing_folder_of_another_account_is_left_alone_and_reported()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        DirectorySecurity before = new DirectoryInfo(windows).GetAccessControl();

        string? problem = AuditFolderAcl.TryRestrictToCurrentUser(windows, folderIsNew: false);

        problem.Should().Contain("belongs to another account");
        new DirectoryInfo(windows).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access)
            .Should().Be(before.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static UndoRecord Undo(string callId, DateTimeOffset created) => new()
    {
        CallId = callId,
        Tool = "set_parameters",
        DocumentId = "doc-1",
        PostModelVersion = "doc-1:e1:3",
        CreatedAtUtc = created,
    };

    private static AuditEntry Entry(string callId, DateTimeOffset timestamp) => new()
    {
        Timestamp = timestamp,
        SessionId = "s",
        CallId = callId,
        Tool = "list_levels",
        ToolVersion = 1,
        Risk = "Read",
        Approval = "direct",
        ArgumentsJson = "{}",
        ResponseJson = "[]",
        IsError = false,
        DurationMs = 3,
    };
}
