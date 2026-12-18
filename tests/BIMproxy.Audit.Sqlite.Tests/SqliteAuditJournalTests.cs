// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Idempotency;
using BIMproxy.Core.Writes;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite.Tests;

public sealed class SqliteAuditJournalTests : IDisposable
{
    private readonly string _tempDir;

    public SqliteAuditJournalTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "bimproxy-audit-tests-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp folder; must not fail test teardown.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }

    [Fact]
    public void A_damaged_journal_is_set_aside_and_a_fresh_one_starts()
    {
        string dbPath = DbPath("damaged.db");
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            for (int i = 0; i < 300; i++)
            {
                _ = journal.Append(CreateEntry("c" + i.ToString(CultureInfo.InvariantCulture)));
            }
        }

        // Overwrite a few b-tree pages in the middle of the file (not the header).
        using (var stream = new FileStream(dbPath, FileMode.Open, FileAccess.Write))
        {
            stream.Position = 4096 * 3;
            byte[] garbage = Enumerable.Repeat((byte)0xA5, 4096 * 4).ToArray();
            stream.Write(garbage, 0, garbage.Length);
        }

        using var reopened = new SqliteAuditJournal(dbPath);

        reopened.SetAsideCorruptFile.Should().NotBeNull();
        File.Exists(reopened.SetAsideCorruptFile).Should().BeTrue("the damaged journal is kept, never deleted");
        reopened.GetRecent(10).Should().BeEmpty();
        AuditRecord first = reopened.Append(CreateEntry("after"));
        first.Sequence.Should().Be(1);
        reopened.VerifyAll().Should().BeNull();
    }

    [Fact]
    public void A_file_that_is_not_a_database_is_set_aside_too()
    {
        string dbPath = DbPath("garbage.db");
        File.WriteAllBytes(dbPath, Enumerable.Repeat((byte)0x5A, 8192).ToArray());

        using var journal = new SqliteAuditJournal(dbPath);

        journal.SetAsideCorruptFile.Should().NotBeNull();
        journal.Append(CreateEntry("ok")).Sequence.Should().Be(1);
    }

    [Fact]
    public void Append_and_reopen_preserves_hash_chain()
    {
        string dbPath = DbPath("reopen.db");

        AuditRecord first;
        AuditRecord second;
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            first = journal.Append(CreateEntry("c1"));
            second = journal.Append(CreateEntry("c2"));
        }

        AuditRecord third;
        using (var reopened = new SqliteAuditJournal(dbPath))
        {
            third = reopened.Append(CreateEntry("c3"));
            reopened.VerifyAll().Should().BeNull();
            reopened.GetRecent(10).Select(r => r.Sequence).Should().Equal(3, 2, 1);
        }

        first.Sequence.Should().Be(1);
        first.PreviousHash.Should().Be(AuditHashChain.GenesisHash);
        second.Sequence.Should().Be(2);
        second.PreviousHash.Should().Be(first.Hash);
        third.Sequence.Should().Be(3);
        third.PreviousHash.Should().Be(second.Hash);
    }

    [Fact]
    public void Chain_fields_are_stored_only_when_set_and_keep_the_chain_verifiable()
    {
        string dbPath = DbPath("chain.db");
        AuditEntry plain = CreateEntry("c-plain");
        AuditEntry inner = CreateEntry("c-inner") with
        {
            ChainId = "chain-1",
            ChainStep = 1,
            ChainDefinitionJson = "{\"steps\":[{\"tool\":\"list_levels\",\"arguments\":{}}],\"return\":{\"from\":\"$1.data.items\",\"count\":true}}",
        };

        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.Append(plain);
            journal.Append(inner);
        }

        using (var reopened = new SqliteAuditJournal(dbPath))
        {
            reopened.VerifyAll().Should().BeNull();
            AuditRecord[] records = [.. reopened.GetRecent(10).Reverse()];
            records[0].Entry.ChainId.Should().BeNull();
            records[1].Entry.ChainId.Should().Be("chain-1");
            records[1].Entry.ChainStep.Should().Be(1);
            records[1].Entry.ChainDefinitionJson.Should().Be(inner.ChainDefinitionJson);
        }

        using SqliteConnection raw = OpenRaw(dbPath);
        using SqliteCommand cmd = raw.CreateCommand();
        cmd.CommandText = "SELECT entry_json FROM entries WHERE sequence = 1;";
        ((string)cmd.ExecuteScalar()!).Should().NotContain("chain", "an entry outside a chain is written as before, so its hash is unchanged");
    }

    [Fact]
    public void Record_read_back_verifies_with_audit_hash_chain_and_uses_canonical_json()
    {
        string dbPath = DbPath("canonical.db");
        AuditEntry richEntry = new()
        {
            Timestamp = new DateTimeOffset(2026, 11, 27, 9, 15, 30, 123, TimeSpan.FromHours(1)),
            SessionId = "session-42",
            CallId = "call-rich-1",
            ClientName = "Claude Desktop",
            Tool = "set_parameters",
            ToolVersion = 2,
            Risk = "Write",
            Approval = "confirmed",
            DocumentId = "0123456789abcdef",
            DocumentTitle = "Tour Horizon — Niveau +3 <test>",
            ArgumentsJson = "{\"ids\":[101,202],\"comment\":\"line1\\nline2\"}",
            ResponseJson = "[{\"type\":\"text\",\"text\":\"{\\\"ok\\\":true}\"}]",
            IsError = false,
            ErrorCode = null,
            AffectedElements =
            [
                new ElementRef(101, "uid-101"),
                new ElementRef(202, "uid-202"),
            ],
            DurationMs = 147,
        };
        AuditEntry errorEntry = new()
        {
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-2),
            SessionId = "session-42",
            CallId = "call-err-2",
            ClientName = null,
            Tool = "list_levels",
            ToolVersion = 1,
            Risk = "Read",
            Approval = "direct",
            DocumentId = null,
            DocumentTitle = null,
            ArgumentsJson = "{}",
            ResponseJson = "[{\"type\":\"text\",\"text\":\"error\"}]",
            IsError = true,
            ErrorCode = "no_active_document",
            AffectedElements = [],
            DurationMs = 2,
        };

        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.Append(richEntry);
            journal.Append(errorEntry);
        }

        using (var reopened = new SqliteAuditJournal(dbPath))
        {
            IReadOnlyList<AuditRecord> recent = reopened.GetRecent(10);
            recent.Should().HaveCount(2);

            List<AuditRecord> inOrder = recent.Reverse().ToList();
            AuditHashChain.Verify(inOrder).Should().BeNull();
            reopened.VerifyAll().Should().BeNull();

            inOrder[0].Entry.AffectedElements.Should().Equal(richEntry.AffectedElements);
            inOrder[0].Entry.DocumentTitle.Should().Be(richEntry.DocumentTitle);
            inOrder[1].Entry.IsError.Should().BeTrue();
            inOrder[1].Entry.ErrorCode.Should().Be("no_active_document");
        }

        // Verify stored entry_json is camelCase and not indented.
        using SqliteConnection raw = OpenRaw(dbPath);
        using SqliteCommand cmd = raw.CreateCommand();
        cmd.CommandText = "SELECT entry_json FROM entries WHERE sequence = 1;";
        string storedJson = (string)cmd.ExecuteScalar()!;
        storedJson.Should().Contain("\"callId\":\"call-rich-1\"");
        storedJson.Should().Contain("\"affectedElements\":[{\"id\":101,\"uniqueId\":\"uid-101\"}");
        storedJson.Should().NotContain("\n").And.NotContain("\r");
    }

    [Fact]
    public void Schema_uses_wal_mode_and_user_version_four()
    {
        string dbPath = DbPath("schema.db");

        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.Append(CreateEntry("c1"));
        }

        using SqliteConnection raw = OpenRaw(dbPath);
        using (SqliteCommand modeCmd = raw.CreateCommand())
        {
            modeCmd.CommandText = "PRAGMA journal_mode;";
            string mode = (string)modeCmd.ExecuteScalar()!;
            mode.Should().BeEquivalentTo("wal");
        }

        using (SqliteCommand versionCmd = raw.CreateCommand())
        {
            versionCmd.CommandText = "PRAGMA user_version;";
            long version = Convert.ToInt64(versionCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            version.Should().Be(4);
        }
    }

    [Fact]
    public void Undo_records_persist_across_reopen_and_mark_undone()
    {
        string dbPath = DbPath("undo-records.db");
        DateTimeOffset created = DateTimeOffset.UtcNow.AddMinutes(-1);

        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.Save(new UndoRecord
            {
                CallId = "w-1",
                Tool = "set_parameters",
                DocumentId = "doc-1",
                PostModelVersion = "doc-1:e1:3",
                CreatedAtUtc = created,
                CreatedElements = [new UndoCreatedElement(101, "uid-101")],
                Operations =
                [
                    new UndoOperation(
                        202,
                        "uid-202",
                        UndoOperationKind.SetParameter,
                        ParameterKey: "ALL_MODEL_INSTANCE_COMMENTS",
                        ValueKind: UndoValueKind.Text,
                        StringValue: "Before"),
                ],
            });
        }

        using (var reopened = new SqliteAuditJournal(dbPath))
        {
            UndoRecord? loaded = reopened.TryGet("w-1");
            loaded.Should().NotBeNull();
            loaded!.CanUndo.Should().BeTrue();
            loaded.CreatedElements.Should().ContainSingle(e => e.UniqueId == "uid-101");
            loaded.Operations.Should().ContainSingle(o => o.StringValue == "Before");

            reopened.TryMarkUndone("w-1", "u-1", created.AddMinutes(2)).Should().BeTrue();
            reopened.TryMarkUndone("w-1", "u-2", created.AddMinutes(3)).Should().BeFalse();
        }

        using (var reopenedAgain = new SqliteAuditJournal(dbPath))
        {
            UndoRecord? afterUndo = reopenedAgain.TryGet("w-1");
            afterUndo.Should().NotBeNull();
            afterUndo!.IsUndone.Should().BeTrue();
            afterUndo.UndoneByCallId.Should().Be("u-1");
            afterUndo.CanUndo.Should().BeFalse();
        }
    }

    [Fact]
    public void A_wall_state_operation_persists_with_its_points_and_text()
    {
        string dbPath = DbPath("wall-state.db");
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.Save(new UndoRecord
            {
                CallId = "w-2",
                Tool = "modify_wall",
                DocumentId = "doc-1",
                PostModelVersion = "doc-1:e1:4",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Operations =
                [
                    new UndoOperation(7, "uid-7", UndoOperationKind.RestoreWallState, ParameterKey: "curve", StringValue: "1.5;2;0", PointA: [0, 0, 0], PointB: [3, 0, 0]),
                    new UndoOperation(7, "uid-7", UndoOperationKind.RestoreWallState, ParameterKey: "attachTop", StringValue: "11,12"),
                ],
            });
        }

        using var reopened = new SqliteAuditJournal(dbPath);
        UndoRecord loaded = reopened.TryGet("w-2")!;
        loaded.CanUndo.Should().BeTrue();
        loaded.Operations.Select(o => o.Kind).Should().OnlyContain(k => k == UndoOperationKind.RestoreWallState);
        loaded.Operations[0].PointB.Should().Equal(3, 0, 0);
        loaded.Operations[0].StringValue.Should().Be("1.5;2;0");
        loaded.Operations[1].StringValue.Should().Be("11,12");
    }

    [Fact]
    public void Idempotency_records_persist_across_reopen_and_expired_records_are_purged_on_start()
    {
        string dbPath = DbPath("idempotency.db");
        DateTimeOffset now = DateTimeOffset.UtcNow;

        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.Put(new IdempotencyRecord("k-live", "delete_elements", "hash-1", "{\"ok\":1}", now, now.AddHours(24)));
            journal.Put(new IdempotencyRecord("k-expired", "delete_elements", "hash-2", "{\"ok\":2}", now.AddHours(-25), now.AddHours(-1)));
        }

        using (var reopened = new SqliteAuditJournal(dbPath))
        {
            IdempotencyRecord? live = reopened.TryGet("k-live", now.AddMinutes(5));
            live.Should().NotBeNull();
            live!.RequestHash.Should().Be("hash-1");
            live.ResultJson.Should().Be("{\"ok\":1}");

            reopened.TryGet("k-expired", now).Should().BeNull("expired entries are purged on start");
        }
    }

    [Fact]
    public void Schema_v1_migrates_cleanly_to_v2_preserving_hash_chain()
    {
        string dbPath = DbPath("migrate-v1.db");
        AuditEntry entry = CreateEntry("legacy-1");
        AuditRecord chained = AuditHashChain.Chain(null, entry);

        using (SqliteConnection raw = OpenRaw(dbPath))
        {
            using SqliteCommand cmd = raw.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE entries (
                    sequence INTEGER PRIMARY KEY,
                    previous_hash TEXT NOT NULL,
                    hash TEXT NOT NULL,
                    entry_json TEXT NOT NULL
                );
                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();

            using SqliteCommand insert = raw.CreateCommand();
            insert.CommandText = "INSERT INTO entries (sequence, previous_hash, hash, entry_json) VALUES ($s, $p, $h, $j);";
            insert.Parameters.AddWithValue("$s", chained.Sequence);
            insert.Parameters.AddWithValue("$p", chained.PreviousHash);
            insert.Parameters.AddWithValue("$h", chained.Hash);
            insert.Parameters.AddWithValue("$j", JsonSerializer.Serialize(entry, SqliteAuditJsonContext.Default.AuditEntry));
            insert.ExecuteNonQuery();
        }

        using var migrated = new SqliteAuditJournal(dbPath);
        migrated.VerifyAll().Should().BeNull();
        migrated.GetRecent(10).Should().ContainSingle().Which.Entry.CallId.Should().Be("legacy-1");

        DateTimeOffset now = DateTimeOffset.UtcNow;
        migrated.Put(new IdempotencyRecord("k-after-migrate", "delete_elements", "h", "{}", now, now.AddHours(24)));
        migrated.TryGet("k-after-migrate", now).Should().NotBeNull();
    }

    [Fact]
    public void Two_journals_on_one_file_chain_their_appends_after_each_other()
    {
        string dbPath = DbPath("shared.db");

        using (var first = new SqliteAuditJournal(dbPath))
        using (var second = new SqliteAuditJournal(dbPath))
        {
            for (int i = 0; i < 5; i++)
            {
                first.Append(CreateEntry("a" + i)).Sequence.Should().Be((2 * i) + 1);
                second.Append(CreateEntry("b" + i)).Sequence.Should().Be((2 * i) + 2);
            }

            first.VerifyAll().Should().BeNull();
        }

        using var reopened = new SqliteAuditJournal(dbPath);
        reopened.VerifyAll().Should().BeNull();
        reopened.GetRecent(1).Single().Sequence.Should().Be(10);
    }

    [Fact]
    public async Task Concurrent_appends_produce_contiguous_sequences_and_intact_chain()
    {
        const int threadCount = 8;
        const int appendsPerThread = 100;
        string dbPath = DbPath("concurrent.db");

        var returnedSequences = new ConcurrentBag<long>();
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            using var startBarrier = new Barrier(threadCount);
            Task[] workers = Enumerable.Range(0, threadCount)
                .Select(worker => Task.Run(() =>
                {
                    startBarrier.SignalAndWait(TimeSpan.FromSeconds(10));
                    for (int i = 0; i < appendsPerThread; i++)
                    {
                        AuditRecord record = journal.Append(CreateEntry($"t{worker}-{i}"));
                        returnedSequences.Add(record.Sequence);
                    }
                }))
                .ToArray();

            await Task.WhenAll(workers);
            journal.VerifyAll().Should().BeNull();
        }

        int expectedTotal = threadCount * appendsPerThread;
        returnedSequences.OrderBy(s => s).Should().Equal(Enumerable.Range(1, expectedTotal).Select(i => (long)i));

        using var reopened = new SqliteAuditJournal(dbPath);
        reopened.VerifyAll().Should().BeNull();
        reopened.GetRecent(1).Single().Sequence.Should().Be(expectedTotal);
    }

    [Fact]
    public void Update_and_delete_are_refused_by_triggers()
    {
        string dbPath = DbPath("append-only.db");
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.Append(CreateEntry("c1"));
            journal.Append(CreateEntry("c2"));
        }

        using SqliteConnection raw = OpenRaw(dbPath);

        Action update = () =>
        {
            using SqliteCommand cmd = raw.CreateCommand();
            cmd.CommandText = "UPDATE entries SET entry_json = '{}' WHERE sequence = 1;";
            cmd.ExecuteNonQuery();
        };
        update.Should().Throw<SqliteException>()
            .WithMessage("*BIMproxy audit journal is append-only*");

        Action delete = () =>
        {
            using SqliteCommand cmd = raw.CreateCommand();
            cmd.CommandText = "DELETE FROM entries WHERE sequence = 1;";
            cmd.ExecuteNonQuery();
        };
        delete.Should().Throw<SqliteException>()
            .WithMessage("*BIMproxy audit journal is append-only*");
    }

    [Fact]
    public void Tampered_entry_json_is_detected_with_offending_sequence()
    {
        string dbPath = DbPath("tamper.db");
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            for (int i = 1; i <= 5; i++)
            {
                journal.Append(CreateEntry("c" + i.ToString(CultureInfo.InvariantCulture)));
            }
        }

        using (SqliteConnection raw = OpenRaw(dbPath))
        {
            DropAllTriggers(raw);
            using SqliteCommand select = raw.CreateCommand();
            select.CommandText = "SELECT entry_json FROM entries WHERE sequence = 3;";
            string originalJson = (string)select.ExecuteScalar()!;
            string tamperedJson = originalJson.Replace("\"callId\":\"c3\"", "\"callId\":\"tampered\"", StringComparison.Ordinal);

            using SqliteCommand update = raw.CreateCommand();
            update.CommandText = "UPDATE entries SET entry_json = $json WHERE sequence = 3;";
            update.Parameters.AddWithValue("$json", tamperedJson);
            update.ExecuteNonQuery();
        }

        using var reopened = new SqliteAuditJournal(dbPath);
        reopened.VerifyAll().Should().Be(3);
    }

    [Fact]
    public void Tampered_unparseable_entry_json_is_detected_with_offending_sequence()
    {
        string dbPath = DbPath("tamper-corrupt-json.db");
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            for (int i = 1; i <= 4; i++)
            {
                journal.Append(CreateEntry("c" + i.ToString(CultureInfo.InvariantCulture)));
            }
        }

        using (SqliteConnection raw = OpenRaw(dbPath))
        {
            DropAllTriggers(raw);
            using SqliteCommand update = raw.CreateCommand();
            update.CommandText = "UPDATE entries SET entry_json = 'not-valid-json' WHERE sequence = 2;";
            update.ExecuteNonQuery();
        }

        using var reopened = new SqliteAuditJournal(dbPath);
        reopened.VerifyAll().Should().Be(2);
    }

    [Fact]
    public void VerifyAll_streams_across_multiple_pages()
    {
        const int totalRecords = SqliteAuditJournal.PageSize + 50;
        const long tamperSequence = SqliteAuditJournal.PageSize + 25;
        string dbPath = DbPath("paged-verify.db");

        // Insert > 1000 valid chained records in a single transaction to keep the test fast while exercising paging.
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.VerifyAll().Should().BeNull();
        }

        using (SqliteConnection raw = OpenRaw(dbPath))
        {
            using SqliteTransaction tx = raw.BeginTransaction();
            using SqliteCommand insert = raw.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText =
                "INSERT INTO entries (sequence, previous_hash, hash, entry_json) " +
                "VALUES ($seq, $prev, $hash, $json);";
            SqliteParameter pSeq = insert.Parameters.Add("$seq", SqliteType.Integer);
            SqliteParameter pPrev = insert.Parameters.Add("$prev", SqliteType.Text);
            SqliteParameter pHash = insert.Parameters.Add("$hash", SqliteType.Text);
            SqliteParameter pJson = insert.Parameters.Add("$json", SqliteType.Text);

            AuditRecord? last = null;
            for (int i = 1; i <= totalRecords; i++)
            {
                AuditEntry entry = CreateEntry("p" + i.ToString(CultureInfo.InvariantCulture));
                AuditRecord record = AuditHashChain.Chain(last, entry);
                pSeq.Value = record.Sequence;
                pPrev.Value = record.PreviousHash;
                pHash.Value = record.Hash;
                pJson.Value = JsonSerializer.Serialize(entry, SqliteAuditJsonContext.Default.AuditEntry);
                insert.ExecuteNonQuery();
                last = record;
            }

            tx.Commit();
        }

        using (var reopened = new SqliteAuditJournal(dbPath))
        {
            reopened.VerifyAll().Should().BeNull();
            AuditRecord next = reopened.Append(CreateEntry("after-page"));
            next.Sequence.Should().Be(totalRecords + 1);
            reopened.VerifyAll().Should().BeNull();
        }

        using (SqliteConnection raw = OpenRaw(dbPath))
        {
            DropAllTriggers(raw);
            using SqliteCommand select = raw.CreateCommand();
            select.CommandText = "SELECT entry_json FROM entries WHERE sequence = $seq;";
            select.Parameters.AddWithValue("$seq", tamperSequence);
            string original = (string)select.ExecuteScalar()!;

            using SqliteCommand update = raw.CreateCommand();
            update.CommandText = "UPDATE entries SET entry_json = $json WHERE sequence = $seq;";
            update.Parameters.AddWithValue("$json", original.Replace("\"durationMs\":3", "\"durationMs\":999", StringComparison.Ordinal));
            update.Parameters.AddWithValue("$seq", tamperSequence);
            update.ExecuteNonQuery();
        }

        using var afterTamper = new SqliteAuditJournal(dbPath);
        afterTamper.VerifyAll().Should().Be(tamperSequence);
    }

    [Fact]
    public void GetRecent_returns_newest_first_and_validates_count()
    {
        string dbPath = DbPath("recent.db");
        using var journal = new SqliteAuditJournal(dbPath);
        journal.GetRecent(5).Should().BeEmpty();

        for (int i = 1; i <= 5; i++)
        {
            journal.Append(CreateEntry("c" + i.ToString(CultureInfo.InvariantCulture)));
        }

        journal.GetRecent(0).Should().BeEmpty();
        journal.GetRecent(3).Select(r => r.Entry.CallId).Should().Equal("c5", "c4", "c3");
        journal.GetRecent(20).Select(r => r.Entry.CallId).Should().Equal("c5", "c4", "c3", "c2", "c1");

        Action negative = () => journal.GetRecent(-1);
        negative.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ExportJsonLines_writes_one_parseable_utf8_lf_line_per_record()
    {
        string dbPath = DbPath("export.db");
        using var journal = new SqliteAuditJournal(dbPath);

        // Empty journal exports zero bytes.
        using (var emptyStream = new MemoryStream())
        {
            journal.ExportJsonLines(emptyStream);
            emptyStream.Length.Should().Be(0);
        }

        AuditRecord r1 = journal.Append(CreateEntry("c1") with { ArgumentsJson = "{\"note\":\"line1\\nline2 — é\"}" });
        AuditRecord r2 = journal.Append(CreateEntry("c2") with { IsError = true, ErrorCode = "timeout" });
        AuditRecord r3 = journal.Append(CreateEntry("c3"));

        using var stream = new MemoryStream();
        journal.ExportJsonLines(stream);
        stream.CanWrite.Should().BeTrue("ExportJsonLines must not close the caller's stream");

        byte[] bytes = stream.ToArray();
        // Must be UTF-8 without BOM and LF-only line endings.
        bytes.Take(3).Should().NotEqual([0xEF, 0xBB, 0xBF]);
        bytes[^1].Should().Be((byte)'\n');

        string content = Encoding.UTF8.GetString(bytes);
        content.Should().NotContain("\r\n");

        string[] lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(3);

        var exportedRecords = new List<AuditRecord>(3);
        foreach (string line in lines)
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            root.TryGetProperty("sequence", out _).Should().BeTrue();
            root.TryGetProperty("previousHash", out _).Should().BeTrue();
            root.TryGetProperty("hash", out _).Should().BeTrue();
            root.TryGetProperty("entry", out JsonElement entryElement).Should().BeTrue();
            entryElement.ValueKind.Should().Be(JsonValueKind.Object);

            AuditRecord? parsed = JsonSerializer.Deserialize(line, SqliteAuditJsonContext.Default.AuditRecord);
            parsed.Should().NotBeNull();
            exportedRecords.Add(parsed!);
        }

        exportedRecords.Select(r => (r.Sequence, r.PreviousHash, r.Hash, r.Entry.CallId))
            .Should().Equal(
                (r1.Sequence, r1.PreviousHash, r1.Hash, "c1"),
                (r2.Sequence, r2.PreviousHash, r2.Hash, "c2"),
                (r3.Sequence, r3.PreviousHash, r3.Hash, "c3"));
        AuditHashChain.Verify(exportedRecords).Should().BeNull();
    }

    [Fact]
    public void ExportJsonLines_validates_stream_arguments()
    {
        string dbPath = DbPath("export-args.db");
        using var journal = new SqliteAuditJournal(dbPath);

        Action nullStream = () => journal.ExportJsonLines(null!);
        nullStream.Should().Throw<ArgumentNullException>();

        using var readOnly = new MemoryStream([], writable: false);
        Action notWritable = () => journal.ExportJsonLines(readOnly);
        notWritable.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Corrupted_file_is_set_aside_instead_of_blocking_the_journal()
    {
        string dbPath = DbPath("corrupt.db");
        File.WriteAllText(dbPath, "this is definitely not a sqlite database header", Encoding.UTF8);

        using var journal = new SqliteAuditJournal(dbPath);
        journal.SetAsideCorruptFile.Should().NotBeNull();
        File.ReadAllText(journal.SetAsideCorruptFile!).Should().StartWith("this is definitely not");
    }

    [Fact]
    public void Locked_file_throws_audit_journal_unavailable_exception()
    {
        string dbPath = DbPath("locked.db");
        using (var journal = new SqliteAuditJournal(dbPath))
        {
            journal.Append(CreateEntry("c1"));
        }

        using FileStream exclusiveLock = new(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Action open = () => _ = new SqliteAuditJournal(dbPath);
        open.Should().Throw<AuditJournalUnavailableException>();
    }

    [Fact]
    public void Uncreatable_directory_throws_audit_journal_unavailable_exception()
    {
        string blockingFile = DbPath("file-not-a-dir");
        File.WriteAllText(blockingFile, "x", Encoding.UTF8);
        string dbPath = Path.Combine(blockingFile, "audit.db");

        Action open = () => _ = new SqliteAuditJournal(dbPath);
        open.Should().Throw<AuditJournalUnavailableException>();
    }

    [Fact]
    public void Unsupported_schema_version_throws_audit_journal_unavailable_exception()
    {
        string dbPath = DbPath("future-schema.db");
        using (SqliteConnection raw = OpenRaw(dbPath))
        {
            using SqliteCommand cmd = raw.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99;";
            cmd.ExecuteNonQuery();
        }

        Action open = () => _ = new SqliteAuditJournal(dbPath);
        open.Should().Throw<AuditJournalUnavailableException>()
            .WithMessage("*schema version*");
    }

    [Fact]
    public void Constructor_creates_missing_parent_directory()
    {
        string nestedPath = Path.Combine(_tempDir, "nested", "folder", "audit.db");

        using var journal = new SqliteAuditJournal(nestedPath);
        journal.Append(CreateEntry("c1"));

        File.Exists(nestedPath).Should().BeTrue();
    }

    [Fact]
    public void DefaultPath_is_in_the_audit_folder_of_the_data_root() =>
        SqliteAuditJournal.DefaultPath.Should().Be(Path.Combine(BimproxyPaths.DataRoot, "audit", "audit.db"));

    [Fact]
    public void Disposed_journal_rejects_operations_and_allows_repeated_dispose()
    {
        string dbPath = DbPath("disposed.db");
        var journal = new SqliteAuditJournal(dbPath);
        journal.Dispose();
        journal.Dispose();

        Action append = () => journal.Append(CreateEntry("c1"));
        append.Should().Throw<ObjectDisposedException>();

        Action recent = () => journal.GetRecent(1);
        recent.Should().Throw<ObjectDisposedException>();

        Action verify = () => journal.VerifyAll();
        verify.Should().Throw<ObjectDisposedException>();

        using var stream = new MemoryStream();
        Action export = () => journal.ExportJsonLines(stream);
        export.Should().Throw<ObjectDisposedException>();
    }

    private string DbPath(string fileName) => Path.Combine(_tempDir, fileName);

    private static SqliteConnection OpenRaw(string dbPath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    private static void DropAllTriggers(SqliteConnection raw)
    {
        var triggerNames = new List<string>();
        using (SqliteCommand query = raw.CreateCommand())
        {
            query.CommandText = "SELECT name FROM sqlite_master WHERE type = 'trigger';";
            using SqliteDataReader reader = query.ExecuteReader();
            while (reader.Read())
            {
                triggerNames.Add(reader.GetString(0));
            }
        }

        triggerNames.Should().NotBeEmpty("append-only triggers should exist before dropping them");
        foreach (string name in triggerNames)
        {
            using SqliteCommand drop = raw.CreateCommand();
            drop.CommandText = $"DROP TRIGGER \"{name}\";";
            drop.ExecuteNonQuery();
        }
    }

    private static AuditEntry CreateEntry(string callId) => new()
    {
        Timestamp = DateTimeOffset.UtcNow.AddMinutes(-3),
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
