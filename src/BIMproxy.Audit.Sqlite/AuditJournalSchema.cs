// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite;

/// <summary>Creates the audit journal tables and migrates older schema versions (<c>PRAGMA user_version</c>).</summary>
internal static class AuditJournalSchema
{
    /// <summary>Recreated after a retention purge, which drops it to delete the expired entries.</summary>
    public const string AppendOnlyDeleteTrigger =
        "CREATE TRIGGER IF NOT EXISTS entries_no_delete BEFORE DELETE ON entries " +
        "BEGIN SELECT RAISE(ABORT, 'BIMproxy audit journal is append-only'); END;";

    private const int CurrentSchemaVersion = 4;

    private const string CheckpointDdl =
        "CREATE TABLE IF NOT EXISTS audit_checkpoint (" +
        "id INTEGER PRIMARY KEY CHECK (id = 1), sequence INTEGER NOT NULL, hash TEXT NOT NULL, " +
        "purged_at_utc TEXT NOT NULL, purged_count INTEGER NOT NULL);";

    public static void Initialize(SqliteConnection connection)
    {
        using (SqliteCommand walCommand = connection.CreateCommand())
        {
            walCommand.CommandText = "PRAGMA journal_mode = WAL;";
            _ = walCommand.ExecuteScalar();
        }

        long version;
        using (SqliteCommand versionCommand = connection.CreateCommand())
        {
            versionCommand.CommandText = "PRAGMA user_version;";
            object? raw = versionCommand.ExecuteScalar();
            version = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
        }

        if (version == CurrentSchemaVersion)
        {
            return;
        }

        if (version == 1)
        {
            using SqliteTransaction migrateTx = connection.BeginTransaction();
            using SqliteCommand migrateDdl = connection.CreateCommand();
            migrateDdl.Transaction = migrateTx;
            migrateDdl.CommandText =
                """
                CREATE TABLE IF NOT EXISTS idempotency (
                    key TEXT PRIMARY KEY,
                    tool TEXT NOT NULL,
                    request_hash TEXT NOT NULL,
                    result_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    expires_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_idempotency_expires ON idempotency (expires_at_utc);

                CREATE TABLE IF NOT EXISTS undo_records (
                    call_id TEXT PRIMARY KEY,
                    document_id TEXT NOT NULL,
                    tool TEXT NOT NULL,
                    record_json TEXT NOT NULL,
                    is_undone INTEGER NOT NULL DEFAULT 0,
                    undone_at_utc TEXT NULL,
                    undone_by_call_id TEXT NULL,
                    created_at_utc TEXT NOT NULL
                );

                PRAGMA user_version = 3;
                """;
            migrateDdl.ExecuteNonQuery();
            migrateTx.Commit();
            version = 3;
        }

        if (version == 2)
        {
            using SqliteTransaction migrateTx = connection.BeginTransaction();
            using SqliteCommand migrateDdl = connection.CreateCommand();
            migrateDdl.Transaction = migrateTx;
            migrateDdl.CommandText =
                """
                CREATE TABLE IF NOT EXISTS undo_records (
                    call_id TEXT PRIMARY KEY,
                    document_id TEXT NOT NULL,
                    tool TEXT NOT NULL,
                    record_json TEXT NOT NULL,
                    is_undone INTEGER NOT NULL DEFAULT 0,
                    undone_at_utc TEXT NULL,
                    undone_by_call_id TEXT NULL,
                    created_at_utc TEXT NOT NULL
                );

                PRAGMA user_version = 3;
                """;
            migrateDdl.ExecuteNonQuery();
            migrateTx.Commit();
            version = 3;
        }

        if (version == 3)
        {
            using SqliteTransaction migrateTx = connection.BeginTransaction();
            using SqliteCommand migrateDdl = connection.CreateCommand();
            migrateDdl.Transaction = migrateTx;
            migrateDdl.CommandText = CheckpointDdl + "PRAGMA user_version = 4;";
            migrateDdl.ExecuteNonQuery();
            migrateTx.Commit();
            return;
        }

        if (version != 0)
        {
            throw new AuditJournalUnavailableException(
                $"Unsupported audit journal schema version {version.ToString(CultureInfo.InvariantCulture)} (expected {CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)}).");
        }

        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand ddl = connection.CreateCommand();
        ddl.Transaction = transaction;
        ddl.CommandText =
            """
            CREATE TABLE IF NOT EXISTS entries (
                sequence INTEGER PRIMARY KEY,
                previous_hash TEXT NOT NULL,
                hash TEXT NOT NULL,
                entry_json TEXT NOT NULL
            );

            CREATE TRIGGER IF NOT EXISTS entries_no_update
            BEFORE UPDATE ON entries
            BEGIN
                SELECT RAISE(ABORT, 'BIMproxy audit journal is append-only');
            END;

            CREATE TRIGGER IF NOT EXISTS entries_no_delete
            BEFORE DELETE ON entries
            BEGIN
                SELECT RAISE(ABORT, 'BIMproxy audit journal is append-only');
            END;

            CREATE TABLE IF NOT EXISTS idempotency (
                key TEXT PRIMARY KEY,
                tool TEXT NOT NULL,
                request_hash TEXT NOT NULL,
                result_json TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                expires_at_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_idempotency_expires ON idempotency (expires_at_utc);

            CREATE TABLE IF NOT EXISTS undo_records (
                call_id TEXT PRIMARY KEY,
                document_id TEXT NOT NULL,
                tool TEXT NOT NULL,
                record_json TEXT NOT NULL,
                is_undone INTEGER NOT NULL DEFAULT 0,
                undone_at_utc TEXT NULL,
                undone_by_call_id TEXT NULL,
                created_at_utc TEXT NOT NULL
            );

            """ + CheckpointDdl + "PRAGMA user_version = 4;";
        ddl.ExecuteNonQuery();
        transaction.Commit();
    }
}
