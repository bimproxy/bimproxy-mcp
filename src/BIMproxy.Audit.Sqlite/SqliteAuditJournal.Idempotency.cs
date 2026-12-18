// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using BIMproxy.Core.Idempotency;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite;

public sealed partial class SqliteAuditJournal : IIdempotencyStore
{
    /// <inheritdoc />
    public IdempotencyRecord? TryGet(string key, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                return TryGetIdempotencyLocked(key, nowUtc);
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                RecoverFromCorruption();
                return null;
            }
        }
    }

    /// <inheritdoc />
    public void Put(IdempotencyRecord record)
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
                PutIdempotencyLocked(record);
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                RecoverFromCorruption();
                PutIdempotencyLocked(record);
            }
        }
    }

    /// <inheritdoc />
    public int PurgeExpired(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                return PurgeExpiredLocked(nowUtc);
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                RecoverFromCorruption();
                return 0;
            }
            catch (SqliteException ex) when (IsBusy(ex))
            {
                // Another connection holds the write lock (startup maintenance): expired records are purged next time.
                return 0;
            }
        }
    }

    private IdempotencyRecord? TryGetIdempotencyLocked(string key, DateTimeOffset nowUtc)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.CommandText =
            "SELECT key, tool, request_hash, result_json, created_at_utc, expires_at_utc " +
            "FROM idempotency " +
            "WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        DateTimeOffset created = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        DateTimeOffset expires = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        if (expires <= nowUtc)
        {
            return null;
        }

        return new IdempotencyRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            created,
            expires);
    }

    private void PutIdempotencyLocked(IdempotencyRecord record)
    {
        using SqliteTransaction transaction = _connection.BeginTransaction();
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT OR REPLACE INTO idempotency (key, tool, request_hash, result_json, created_at_utc, expires_at_utc) " +
            "VALUES ($key, $tool, $request_hash, $result_json, $created_at_utc, $expires_at_utc);";
        command.Parameters.AddWithValue("$key", record.Key);
        command.Parameters.AddWithValue("$tool", record.Tool);
        command.Parameters.AddWithValue("$request_hash", record.RequestHash);
        command.Parameters.AddWithValue("$result_json", record.ResultJson);
        command.Parameters.AddWithValue("$created_at_utc", record.CreatedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$expires_at_utc", record.ExpiresAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private int PurgeExpiredLocked(DateTimeOffset nowUtc)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM idempotency WHERE expires_at_utc <= $now;";
        command.Parameters.AddWithValue("$now", nowUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        return command.ExecuteNonQuery();
    }
}
