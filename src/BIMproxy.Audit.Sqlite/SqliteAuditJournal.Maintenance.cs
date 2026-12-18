// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using BIMproxy.Core.Audit;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite;

public sealed partial class SqliteAuditJournal
{
    /// <summary>Verifies the entire hash chain from sequence 1 to the end, streaming in pages of 1000 records.</summary>
    /// <returns>The sequence number of the first invalid record</returns>
    public long? VerifyAll()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                (long checkpointSequence, string checkpointHash) = AuditEntryReader.ReadCheckpoint(_connection);
                return AuditHashChain.Verify(AuditEntryReader.StreamAllRecords(_connection, PageSize), checkpointSequence, checkpointHash);
            }
            catch (CorruptEntryException ex)
            {
                return ex.Sequence;
            }
        }
    }

    /// <summary>Startup maintenance, meant to run off the Revit startup thread (it does so by default, see <see cref="AuditJournalOptions.RunMaintenanceInBackground"/>): the retention purge, then the verification of the whole hash chain on a separate read connection, so that tool calls are never blocked while it reads.</summary>
    public void RunMaintenance()
    {
        try
        {
            if (_options.RetentionDays > 0)
            {
                _ = PurgeOlderThan(DateTimeOffset.UtcNow.AddDays(-_options.RetentionDays));
            }

            VerifyOnOwnConnection();
        }
        catch (OperationCanceledException)
        {
            // The journal is being closed: the verification stops, nothing to report.
            Volatile.Write(ref _chainStatus, (int)AuditChainStatus.NotChecked);
        }
        catch (ObjectDisposedException)
        {
            // The journal was closed while the maintenance ran: nothing to report.
            Volatile.Write(ref _chainStatus, (int)AuditChainStatus.NotChecked);
        }
        catch (SqliteException)
        {
            // Busy, locked or unreadable: the journal itself keeps working; the status says the chain could not be read.
            Volatile.Write(ref _chainStatus, (int)AuditChainStatus.Unreadable);
        }
        catch (IOException)
        {
            Volatile.Write(ref _chainStatus, (int)AuditChainStatus.Unreadable);
        }
    }

    private void VerifyOnOwnConnection()
    {
        Volatile.Write(ref _chainStatus, (int)AuditChainStatus.Checking);
        CancellationToken cancellation;
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellation = _cancellation.Token;
        }

        using SqliteConnection connection = OpenReadConnection();

        using SqliteTransaction snapshot = connection.BeginTransaction(deferred: true); // Deferred: a read snapshot, never a write lock (WAL lets writers continue).
        long? broken;
        try
        {
            (long checkpointSequence, string checkpointHash) = AuditEntryReader.ReadCheckpoint(connection);
            broken = AuditHashChain.Verify(WithCancellation(AuditEntryReader.StreamAllRecords(connection, PageSize), cancellation), checkpointSequence, checkpointHash);
        }
        catch (CorruptEntryException ex)
        {
            broken = ex.Sequence;
        }

        if (broken is { } sequence)
        {
            Interlocked.Exchange(ref _chainBrokenAt, sequence);
            Volatile.Write(ref _chainStatus, (int)AuditChainStatus.Broken);
        }
        else
        {
            Volatile.Write(ref _chainStatus, (int)AuditChainStatus.Intact);
        }
    }

    /// <summary>
    /// Retention purge (ADR 0009): removes the entries older than <paramref name="cutoffUtc"/> and the undo records
    /// created before it.
    /// </summary>
    public AuditPurgeResult PurgeOlderThan(DateTimeOffset cutoffUtc)
    {
        CancellationToken cancellation;
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellation = _cancellation.Token;
        }

        ExpiredPrefix prefix;
        try
        {
            prefix = VerifyExpiredPrefix(cutoffUtc, cancellation);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                RecoverFromCorruption();
            }

            return new AuditPurgeResult(0, 0, false);
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                return ApplyPurgeLocked(prefix, cutoffUtc);
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                RecoverFromCorruption();
                return new AuditPurgeResult(0, 0, false);
            }
        }
    }

    /// <summary>The expired entries (verified or not) and the checkpoint they were verified against.</summary>
    private sealed record ExpiredPrefix(long CheckpointSequence, AuditRecord? Last, int Count, bool Skipped);

    private SqliteConnection OpenReadConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = BusyTimeoutSeconds,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    private static IEnumerable<AuditRecord> WithCancellation(IEnumerable<AuditRecord> records, CancellationToken cancellation)
    {
        foreach (AuditRecord record in records)
        {
            cancellation.ThrowIfCancellationRequested();
            yield return record;
        }
    }

    private ExpiredPrefix VerifyExpiredPrefix(DateTimeOffset cutoffUtc, CancellationToken cancellation)
    {
        using SqliteConnection connection = OpenReadConnection();

        using SqliteTransaction snapshot = connection.BeginTransaction(deferred: true); // Deferred: a read snapshot, never a write lock (WAL lets writers continue).
        (long checkpointSequence, string checkpointHash) = AuditEntryReader.ReadCheckpoint(connection);
        long newest;
        using (SqliteCommand max = connection.CreateCommand())
        {
            max.Transaction = snapshot;
            max.CommandText = "SELECT COALESCE(MAX(sequence), 0) FROM entries;";
            newest = Convert.ToInt64(max.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        AuditRecord? last = null;
        int count = 0;

        IEnumerable<AuditRecord> Expired()
        {
            foreach (AuditRecord record in AuditEntryReader.StreamAllRecords(connection, PageSize))
            {
                cancellation.ThrowIfCancellationRequested();
                if (record.Sequence >= newest || record.Entry.Timestamp >= cutoffUtc)
                {
                    yield break;
                }

                last = record;
                count++;
                yield return record;
            }
        }

        bool skipped;
        try
        {
            skipped = AuditHashChain.Verify(Expired(), checkpointSequence, checkpointHash) is not null;
        }
        catch (CorruptEntryException)
        {
            skipped = true;
        }

        return new ExpiredPrefix(checkpointSequence, last, count, skipped);
    }

    private AuditPurgeResult ApplyPurgeLocked(ExpiredPrefix prefix, DateTimeOffset cutoffUtc)
    {
        // Another purge may have moved the checkpoint since the prefix was verified.
        bool stale = AuditEntryReader.ReadCheckpoint(_connection).Sequence != prefix.CheckpointSequence;
        AuditRecord? last = stale ? null : prefix.Last;
        bool skipped = prefix.Skipped;

        int entriesRemoved = 0;
        if (!skipped && last is not null)
        {
            using SqliteTransaction transaction = _connection.BeginTransaction();
            Execute("DROP TRIGGER IF EXISTS entries_no_delete;", transaction);
            using (SqliteCommand delete = _connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM entries WHERE sequence <= $sequence;";
                delete.Parameters.AddWithValue("$sequence", last.Sequence);
                entriesRemoved = delete.ExecuteNonQuery();
            }

            using (SqliteCommand checkpoint = _connection.CreateCommand())
            {
                checkpoint.Transaction = transaction;
                checkpoint.CommandText =
                    "INSERT OR REPLACE INTO audit_checkpoint (id, sequence, hash, purged_at_utc, purged_count) " +
                    "VALUES (1, $sequence, $hash, $now, COALESCE((SELECT purged_count FROM audit_checkpoint WHERE id = 1), 0) + $count);";
                checkpoint.Parameters.AddWithValue("$sequence", last.Sequence);
                checkpoint.Parameters.AddWithValue("$hash", last.Hash);
                checkpoint.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                checkpoint.Parameters.AddWithValue("$count", entriesRemoved);
                checkpoint.ExecuteNonQuery();
            }

            Execute(AuditJournalSchema.AppendOnlyDeleteTrigger, transaction);
            transaction.Commit();
        }

        int undoRemoved;
        using (SqliteCommand undo = _connection.CreateCommand())
        {
            undo.CommandText = "DELETE FROM undo_records WHERE created_at_utc < $cutoff;";
            undo.Parameters.AddWithValue("$cutoff", cutoffUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            undoRemoved = undo.ExecuteNonQuery();
        }

        return new AuditPurgeResult(entriesRemoved, undoRemoved, skipped);
    }

    private void Execute(string sql, SqliteTransaction transaction)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
