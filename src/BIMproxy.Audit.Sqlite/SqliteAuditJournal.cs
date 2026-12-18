// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts;
using BIMproxy.Core.Audit;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite;

/// <summary>
/// Persistent, append-only SQLite audit journal with hash chain verification, JSON Lines export, write
/// idempotency store (<c>idempotency</c> table), and per-call undo records (<c>undo_records</c>). See
/// <c>docs/adr/0009-audit-journal.md</c> and <c>docs/adr/0020-write-pipeline.md</c>.
/// </summary>
public sealed partial class SqliteAuditJournal : IAuditJournal, IDisposable
{
    internal const int PageSize = 1000;
    private const int BusyTimeoutSeconds = 5;

    private readonly object _gate = new();
    private readonly string _connectionString;
    private SqliteConnection _connection;
    private readonly AuditJournalOptions _options;
    private AuditRecord? _lastRecord;
    private bool _disposed;
    private int _chainStatus = (int)AuditChainStatus.NotChecked;
    private long _chainBrokenAt;
    private readonly Task? _maintenance;
    private readonly CancellationTokenSource _cancellation = new();

    /// <summary>Gets the default journal file path under the BIMproxy data folder.</summary>
    public static string DefaultPath => BimproxyPaths.Combine("audit", "audit.db");

    /// <summary>Gets the SQLite database file path used by this journal.</summary>
    public string DatabasePath { get; }

    /// <summary>Gets the path where a damaged journal file was set aside (kept, never deleted) before a fresh journal was started, or null when the journal is healthy.</summary>
    public string? SetAsideCorruptFile { get; private set; }

    /// <summary>Gets the result of the startup verification of the hash chain (see <see cref="RunMaintenance"/>).</summary>
    public AuditChainStatus ChainStatus => (AuditChainStatus)Volatile.Read(ref _chainStatus);

    /// <summary>
    /// Gets the sequence of the first invalid record when <see cref="ChainStatus"/> is
    /// <see cref="AuditChainStatus.Broken"/>.
    /// </summary>
    public long? ChainBrokenAtSequence => ChainStatus == AuditChainStatus.Broken ? Interlocked.Read(ref _chainBrokenAt) : null;

    /// <summary>Gets the problem found when the audit folder could not be restricted to the current user, or null.</summary>
    public string? FolderAclProblem { get; private set; }

    /// <summary>Gets the task of the startup maintenance (retention purge, then chain verification)</summary>
    public Task? MaintenanceTask => _maintenance;

    /// <summary>Opens or creates the SQLite audit journal at <paramref name="databasePath"/> with the default options.</summary>
    public SqliteAuditJournal(string databasePath)
        : this(databasePath, new AuditJournalOptions())
    {
    }

    /// <summary>Opens or creates the SQLite audit journal at <paramref name="databasePath"/>.</summary>
    public SqliteAuditJournal(string databasePath, AuditJournalOptions options)
    {
        if (databasePath is null)
        {
            throw new ArgumentNullException(nameof(databasePath));
        }

        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path must not be empty.", nameof(databasePath));
        }

        _options = options ?? throw new ArgumentNullException(nameof(options));
        DatabasePath = databasePath;
        SqliteConnection? connection = null;
        try
        {
            string? directory = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                bool folderIsNew = !Directory.Exists(directory);
                Directory.CreateDirectory(directory);
                if (_options.RestrictFolderToCurrentUser)
                {
                    FolderAclProblem = AuditFolderAcl.TryRestrictToCurrentUser(directory, folderIsNew);
                }
            }

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
                DefaultTimeout = BusyTimeoutSeconds,
            };

            _connectionString = builder.ToString();
            connection = OpenHealthy();
            AuditJournalSchema.Initialize(connection);
            _lastRecord = AuditEntryReader.ReadLastRecord(connection);
            _connection = connection;
            try
            {
                _ = PurgeExpiredLocked(DateTimeOffset.UtcNow);
            }
            catch (SqliteException ex) when (IsBusy(ex))
            {
                // Busy at open: expired idempotency records are purged on the next call.
            }
            if (_options.RunMaintenanceInBackground)
            {
                _maintenance = Task.Run(() => RunMaintenance());
            }
        }
        catch (AuditJournalUnavailableException)
        {
            connection?.Dispose();
            throw;
        }
        catch (SqliteException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"Cannot open SQLite audit journal (SQLite error {ex.SqliteErrorCode.ToString(CultureInfo.InvariantCulture)}): {ex.Message}", ex);
        }
        catch (IOException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"Cannot access audit journal path: {ex.Message}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"Insufficient permissions to open audit journal: {ex.Message}", ex);
        }
        catch (SecurityException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"Insufficient permissions to open audit journal: {ex.Message}", ex);
        }
        catch (NotSupportedException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"Unsupported audit journal path: {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"Audit journal contains unreadable entry JSON: {ex.Message}", ex);
        }
        catch (DllNotFoundException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"SQLite native library could not be loaded: {ex.Message}", ex);
        }
        catch (TypeInitializationException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"SQLite provider could not be initialized: {ex.Message}", ex);
        }
        catch (BadImageFormatException ex)
        {
            connection?.Dispose();
            throw new AuditJournalUnavailableException($"SQLite native library architecture mismatch: {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    public AuditRecord Append(AuditEntry entry)
    {
        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                return AppendLocked(entry);
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                // A damaged file must never make a tool call fail: set it aside and continue in a fresh journal.
                RecoverFromCorruption();
                return AppendLocked(entry);
            }
        }
    }

    private AuditRecord AppendLocked(AuditEntry entry)
    {
        string entryJson = JsonSerializer.Serialize(entry, SqliteAuditJsonContext.Default.AuditEntry);

        // Immediate transaction: the write lock is held from reading the last record to the insert, so another process
        // sharing the file (a second Revit) never takes the same sequence.
        using SqliteTransaction transaction = _connection.BeginTransaction();
        AuditRecord record = AuditHashChain.Chain(AuditEntryReader.ReadLastRecord(_connection, transaction) ?? _lastRecord, entry);
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT INTO entries (sequence, previous_hash, hash, entry_json) " +
            "VALUES ($sequence, $previous_hash, $hash, $entry_json);";
        command.Parameters.AddWithValue("$sequence", record.Sequence);
        command.Parameters.AddWithValue("$previous_hash", record.PreviousHash);
        command.Parameters.AddWithValue("$hash", record.Hash);
        command.Parameters.AddWithValue("$entry_json", entryJson);
        command.ExecuteNonQuery();
        transaction.Commit();

        _lastRecord = record;
        return record;
    }

    /// <inheritdoc />
    public IReadOnlyList<AuditRecord> GetRecent(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            if (count == 0)
            {
                return Array.Empty<AuditRecord>();
            }

            using SqliteCommand command = _connection.CreateCommand();
            command.CommandText =
                "SELECT sequence, previous_hash, hash, entry_json " +
                "FROM entries " +
                "ORDER BY sequence DESC " +
                "LIMIT $count;";
            command.Parameters.AddWithValue("$count", count);

            var records = new List<AuditRecord>(Math.Min(count, PageSize));
            try
            {
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    records.Add(AuditEntryReader.ReadRecord(reader));
                }
            }
            catch (SqliteException ex) when (IsCorruption(ex))
            {
                // The History must keep working: the damaged file is set aside, the new journal starts empty.
                RecoverFromCorruption();
                return Array.Empty<AuditRecord>();
            }

            return records;
        }
    }

    /// <summary>SQLITE_CORRUPT (11) or SQLITE_NOTADB (26): the file is damaged, not merely busy or locked.</summary>
    private static bool IsCorruption(SqliteException ex) => ex.SqliteErrorCode is 11 or 26;

    private static bool IsBusy(SqliteException ex) => ex.SqliteErrorCode is 5 or 6; // SQLITE_BUSY, SQLITE_LOCKED

    /// <summary>Opens the file; when it is damaged, sets it aside and opens a fresh one in its place.</summary>
    private SqliteConnection OpenHealthy()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using SqliteCommand check = connection.CreateCommand();
            check.CommandText = "PRAGMA quick_check;";
            if (string.Equals(check.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
            {
                return connection;
            }
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            // Damaged beyond opening: handled below like a failed check.
        }

        connection.Dispose();
        SetAside();
        var fresh = new SqliteConnection(_connectionString);
        fresh.Open();
        return fresh;
    }

    private void RecoverFromCorruption()
    {
        _connection.Dispose();
        SetAside();
        _connection = new SqliteConnection(_connectionString);
        _connection.Open();
        AuditJournalSchema.Initialize(_connection);
        _lastRecord = null;
    }

    /// <summary>Renames the damaged file and its WAL/SHM companions: the old journal is kept for investigation.</summary>
    private void SetAside()
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string target = Path.Combine(
            Path.GetDirectoryName(DatabasePath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(DatabasePath) + ".corrupt-" + stamp + Path.GetExtension(DatabasePath));
        foreach (string suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            if (File.Exists(DatabasePath + suffix))
            {
                File.Move(DatabasePath + suffix, target + suffix);
            }
        }

        SetAsideCorruptFile = target;
    }

    /// <summary>Exports every record in sequence order as UTF-8 JSON Lines (<c>\n</c>-terminated), streaming in pages.</summary>
    public void ExportJsonLines(Stream output)
    {
        if (output is null)
        {
            throw new ArgumentNullException(nameof(output));
        }

        if (!output.CanWrite)
        {
            throw new ArgumentException("Output stream must be writable.", nameof(output));
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                foreach (AuditRecord record in AuditEntryReader.StreamAllRecords(_connection, PageSize))
                {
                    byte[] line = JsonSerializer.SerializeToUtf8Bytes(record, SqliteAuditJsonContext.Default.AuditRecord);
                    output.Write(line, 0, line.Length);
                    output.WriteByte((byte)'\n');
                }

                output.Flush();
            }
            catch (CorruptEntryException ex)
            {
                throw new InvalidDataException($"Audit entry at sequence {ex.Sequence.ToString(CultureInfo.InvariantCulture)} contains invalid JSON.", ex);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cancellation.Cancel();
            _connection.Dispose();
        }

        bool finished = _maintenance?.Wait(TimeSpan.FromSeconds(2)) ?? true;
        if (finished)
        {
            _cancellation.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SqliteAuditJournal));
        }
    }
}
