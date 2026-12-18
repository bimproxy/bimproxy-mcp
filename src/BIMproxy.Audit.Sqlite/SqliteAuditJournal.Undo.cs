// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text.Json;
using BIMproxy.Core.Writes;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite;

public sealed partial class SqliteAuditJournal : IUndoStore
{
    /// <inheritdoc />
    public event EventHandler<string>? Undone;

    /// <inheritdoc />
    public void Save(UndoRecord record)
    {
        if (record is null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                SaveUndoLocked(record);
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                RecoverFromCorruption();
                SaveUndoLocked(record);
            }
        }
    }

    /// <inheritdoc />
    public UndoRecord? TryGet(string callId)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return null;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                return TryGetUndoLocked(callId);
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                RecoverFromCorruption();
                return null;
            }
        }
    }

    /// <inheritdoc />
    public bool TryMarkUndone(string callId, string undoneByCallId, DateTimeOffset undoneAtUtc)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return false;
        }

        bool marked;
        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                marked = TryMarkUndoneLocked(callId, undoneByCallId, undoneAtUtc);
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                RecoverFromCorruption();
                marked = false;
            }
        }

        if (marked)
        {
            Undone?.Invoke(this, callId);
        }

        return marked;
    }

    private void SaveUndoLocked(UndoRecord record)
    {
        string json = JsonSerializer.Serialize(record, SqliteAuditJsonContext.Default.UndoRecord);
        using SqliteTransaction transaction = _connection.BeginTransaction();
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT OR REPLACE INTO undo_records (call_id, document_id, tool, record_json, is_undone, undone_at_utc, undone_by_call_id, created_at_utc) " +
            "VALUES ($call_id, $document_id, $tool, $record_json, $is_undone, $undone_at_utc, $undone_by_call_id, $created_at_utc);";
        command.Parameters.AddWithValue("$call_id", record.CallId);
        command.Parameters.AddWithValue("$document_id", record.DocumentId);
        command.Parameters.AddWithValue("$tool", record.Tool);
        command.Parameters.AddWithValue("$record_json", json);
        command.Parameters.AddWithValue("$is_undone", record.IsUndone ? 1 : 0);
        command.Parameters.AddWithValue("$undone_at_utc", record.UndoneAtUtc is { } u ? (object)u.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$undone_by_call_id", record.UndoneByCallId is not null ? (object)record.UndoneByCallId : DBNull.Value);
        command.Parameters.AddWithValue("$created_at_utc", record.CreatedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private UndoRecord? TryGetUndoLocked(string callId)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.CommandText =
            "SELECT record_json, is_undone, undone_at_utc, undone_by_call_id " +
            "FROM undo_records " +
            "WHERE call_id = $call_id;";
        command.Parameters.AddWithValue("$call_id", callId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        string json = reader.GetString(0);
        UndoRecord? record = JsonSerializer.Deserialize(json, SqliteAuditJsonContext.Default.UndoRecord);
        if (record is null)
        {
            return null;
        }

        bool isUndone = reader.GetInt64(1) != 0;
        DateTimeOffset? undoneAt = reader.IsDBNull(2)
            ? null
            : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        string? undoneBy = reader.IsDBNull(3) ? null : reader.GetString(3);
        return record with
        {
            IsUndone = isUndone,
            UndoneAtUtc = undoneAt,
            UndoneByCallId = undoneBy,
        };
    }

    private bool TryMarkUndoneLocked(string callId, string undoneByCallId, DateTimeOffset undoneAtUtc)
    {
        using SqliteTransaction transaction = _connection.BeginTransaction();
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE undo_records " +
            "SET is_undone = 1, undone_at_utc = $undone_at_utc, undone_by_call_id = $undone_by_call_id " +
            "WHERE call_id = $call_id AND is_undone = 0;";
        command.Parameters.AddWithValue("$call_id", callId);
        command.Parameters.AddWithValue("$undone_at_utc", undoneAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$undone_by_call_id", undoneByCallId);
        int affected = command.ExecuteNonQuery();
        transaction.Commit();
        return affected > 0;
    }
}
