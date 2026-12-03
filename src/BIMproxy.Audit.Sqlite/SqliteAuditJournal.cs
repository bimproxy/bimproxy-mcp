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
using BIMproxy.Core.Audit;
using BIMproxy.Core.Idempotency;
using BIMproxy.Core.Writes;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite;

/// <summary>
/// Persistent, append-only SQLite audit journal with hash chain verification, JSON Lines export,
/// write idempotency store (<c>idempotency</c> table), and per-call undo records (<c>undo_records</c>).
/// See <c>docs/adr/0009-audit-journal.md</c> and <c>docs/adr/0020-write-pipeline.md</c>.
/// </summary>
public sealed class SqliteAuditJournal : IAuditJournal, IIdempotencyStore, IUndoStore, IDisposable
{
    internal const int PageSize = 1000;
    private const int CurrentSchemaVersion = 4;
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

    /// <summary>Gets the default journal file path under the user's local application data folder.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy", "audit", "audit.db");

    /// <summary>Gets the SQLite database file path used by this journal.</summary>
    public string DatabasePath { get; }

    /// <summary>
    /// Gets the path where a damaged journal file was set aside (kept, never deleted) before a fresh journal was started,
    /// or null when the journal is healthy. Set at open, or when a write or a read meets a damaged file.
    /// </summary>
    public string? SetAsideCorruptFile { get; private set; }

    /// <summary>Gets the result of the startup verification of the hash chain (see <see cref="RunMaintenance"/>).</summary>
    public AuditChainStatus ChainStatus => (AuditChainStatus)Volatile.Read(ref _chainStatus);

    /// <summary>Gets the sequence of the first invalid record when <see cref="ChainStatus"/> is <see cref="AuditChainStatus.Broken"/>.</summary>
    public long? ChainBrokenAtSequence => ChainStatus == AuditChainStatus.Broken ? Interlocked.Read(ref _chainBrokenAt) : null;

    /// <summary>Gets the problem found when the audit folder could not be restricted to the current user, or null.</summary>
    public string? FolderAclProblem { get; private set; }

    /// <summary>Gets the task of the startup maintenance (retention purge, then chain verification), or null when it was not started.</summary>
    public Task? MaintenanceTask => _maintenance;

    /// <summary>Opens or creates the SQLite audit journal at <paramref name="databasePath"/> with the default options.</summary>
    /// <param name="databasePath">Path to the SQLite database file.</param>
    /// <exception cref="AuditJournalUnavailableException">Thrown when the database cannot be created, opened or initialized.</exception>
    public SqliteAuditJournal(string databasePath)
        : this(databasePath, new AuditJournalOptions())
    {
    }

    /// <summary>Opens or creates the SQLite audit journal at <paramref name="databasePath"/>.</summary>
    /// <param name="databasePath">Path to the SQLite database file.</param>
    /// <param name="options">Retention, folder protection and startup maintenance options.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="databasePath"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="databasePath"/> is empty or whitespace.</exception>
    /// <exception cref="AuditJournalUnavailableException">
    /// Thrown when the database cannot be created, opened, or initialized (locked, corrupted, insufficient permissions, or unsupported schema).
    /// </exception>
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
            InitializeSchema(connection);
            _lastRecord = ReadLastRecord(connection);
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
        AuditRecord record = AuditHashChain.Chain(_lastRecord, entry);
        string entryJson = JsonSerializer.Serialize(entry, SqliteAuditJsonContext.Default.AuditEntry);

        using SqliteTransaction transaction = _connection.BeginTransaction();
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
                    records.Add(ReadRecord(reader));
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
        InitializeSchema(_connection);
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

    /// <summary>
    /// Verifies the entire hash chain from sequence 1 to the end, streaming in pages of 1000 records.
    /// </summary>
    /// <returns>The sequence number of the first invalid record, or <see langword="null"/> when the chain is intact.</returns>
    public long? VerifyAll()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                (long checkpointSequence, string checkpointHash) = ReadCheckpoint(_connection);
                return AuditHashChain.Verify(StreamAllRecords(_connection, PageSize), checkpointSequence, checkpointHash);
            }
            catch (CorruptEntryException ex)
            {
                return ex.Sequence;
            }
        }
    }

    /// <summary>
    /// Startup maintenance, meant to run off the Revit startup thread (it does so by default, see
    /// <see cref="AuditJournalOptions.RunMaintenanceInBackground"/>): the retention purge, then the verification of the
    /// whole hash chain on a separate read connection, so that tool calls are never blocked while it reads.
    /// The outcome is in <see cref="ChainStatus"/>.
    /// </summary>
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

        // One read transaction: a consistent snapshot while the add-in keeps appending.
        using SqliteTransaction snapshot = connection.BeginTransaction(deferred: true); // Deferred: a read snapshot, never a write lock (WAL lets writers continue).
        long? broken;
        try
        {
            (long checkpointSequence, string checkpointHash) = ReadCheckpoint(connection);
            broken = AuditHashChain.Verify(WithCancellation(StreamAllRecords(connection, PageSize), cancellation), checkpointSequence, checkpointHash);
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
    /// created before it. The newest entry is always kept. The hash of the last removed entry is stored in the purge
    /// checkpoint, so the remaining chain stays verifiable. When the part to remove does not verify, nothing is removed
    /// (the evidence stays) and <see cref="AuditPurgeResult.Skipped"/> is true.
    /// </summary>
    /// <param name="cutoffUtc">Entries with an older timestamp are removed.</param>
    /// <returns>What was removed.</returns>
    public AuditPurgeResult PurgeOlderThan(DateTimeOffset cutoffUtc)
    {
        CancellationToken cancellation;
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellation = _cancellation.Token;
        }

        // The expired part is verified on a separate read connection, outside the gate: tool calls are never blocked while it reads.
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

        // The gate is held only for the delete.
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

        // One read transaction: a consistent snapshot while the add-in keeps appending.
        using SqliteTransaction snapshot = connection.BeginTransaction(deferred: true); // Deferred: a read snapshot, never a write lock (WAL lets writers continue).
        (long checkpointSequence, string checkpointHash) = ReadCheckpoint(connection);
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
            foreach (AuditRecord record in StreamAllRecords(connection, PageSize))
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
        // Another purge may have moved the checkpoint since the prefix was verified: then the verified part no longer starts where the checkpoint is.
        bool stale = ReadCheckpoint(_connection).Sequence != prefix.CheckpointSequence;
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

            Execute(AppendOnlyDeleteTrigger, transaction);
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

    private static (long Sequence, string Hash) ReadCheckpoint(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT sequence, hash FROM audit_checkpoint WHERE id = 1;";
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetString(1)) : (0, AuditHashChain.GenesisHash);
    }

    private const string AppendOnlyDeleteTrigger =
        "CREATE TRIGGER IF NOT EXISTS entries_no_delete BEFORE DELETE ON entries " +
        "BEGIN SELECT RAISE(ABORT, 'BIMproxy audit journal is append-only'); END;";

    /// <summary>
    /// Exports every record in sequence order as UTF-8 JSON Lines (<c>\n</c>-terminated), streaming in pages.
    /// Each line has the form <c>{"sequence":...,"previousHash":...,"hash":...,"entry":{...}}</c>.
    /// </summary>
    /// <param name="output">Writable destination stream (left open by this method).</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="output"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="output"/> is not writable.</exception>
    /// <exception cref="InvalidDataException">Thrown when a stored entry cannot be deserialized.</exception>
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
                foreach (AuditRecord record in StreamAllRecords(_connection, PageSize))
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

    private static bool IsBusy(SqliteException ex) => ex.SqliteErrorCode is 5 or 6; // SQLITE_BUSY, SQLITE_LOCKED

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

        // The maintenance takes the gate, so it is awaited outside it. It sees the cancellation at the next record and ends at once; wait at most 2 seconds.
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

    // The purge checkpoint: sequence and hash of the last removed entry (single row), so the remaining chain verifies.
    private const string CheckpointDdl =
        "CREATE TABLE IF NOT EXISTS audit_checkpoint (" +
        "id INTEGER PRIMARY KEY CHECK (id = 1), sequence INTEGER NOT NULL, hash TEXT NOT NULL, " +
        "purged_at_utc TEXT NOT NULL, purged_count INTEGER NOT NULL);";

    private static void InitializeSchema(SqliteConnection connection)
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

    private static AuditRecord? ReadLastRecord(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT sequence, previous_hash, hash, entry_json " +
            "FROM entries " +
            "ORDER BY sequence DESC " +
            "LIMIT 1;";
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return ReadRecord(reader);
    }

    private static IEnumerable<AuditRecord> StreamAllRecords(SqliteConnection connection, int pageSize)
    {
        long? afterSequence = null;
        var page = new List<RawRow>(pageSize);

        while (true)
        {
            page.Clear();
            using (SqliteCommand command = connection.CreateCommand())
            {
                if (afterSequence is null)
                {
                    command.CommandText =
                        "SELECT sequence, previous_hash, hash, entry_json " +
                        "FROM entries " +
                        "ORDER BY sequence ASC " +
                        "LIMIT $limit;";
                }
                else
                {
                    command.CommandText =
                        "SELECT sequence, previous_hash, hash, entry_json " +
                        "FROM entries " +
                        "WHERE sequence > $after " +
                        "ORDER BY sequence ASC " +
                        "LIMIT $limit;";
                    command.Parameters.AddWithValue("$after", afterSequence.Value);
                }

                command.Parameters.AddWithValue("$limit", pageSize);

                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    page.Add(new RawRow(
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3)));
                }
            }

            foreach (RawRow row in page)
            {
                afterSequence = row.Sequence;
                AuditEntry entry = DeserializeEntryOrThrowCorrupt(row.Sequence, row.EntryJson);
                yield return new AuditRecord(row.Sequence, row.PreviousHash, row.Hash, entry);
            }

            if (page.Count < pageSize)
            {
                yield break;
            }
        }
    }

    private static AuditRecord ReadRecord(SqliteDataReader reader)
    {
        long sequence = reader.GetInt64(0);
        string previousHash = reader.GetString(1);
        string hash = reader.GetString(2);
        string entryJson = reader.GetString(3);
        AuditEntry? entry = JsonSerializer.Deserialize(entryJson, SqliteAuditJsonContext.Default.AuditEntry);
        if (entry is null)
        {
            throw new JsonException($"Audit entry at sequence {sequence.ToString(CultureInfo.InvariantCulture)} deserialized to null.");
        }

        return new AuditRecord(sequence, previousHash, hash, entry);
    }

    private static AuditEntry DeserializeEntryOrThrowCorrupt(long sequence, string entryJson)
    {
        try
        {
            AuditEntry? entry = JsonSerializer.Deserialize(entryJson, SqliteAuditJsonContext.Default.AuditEntry);
            return entry ?? throw new CorruptEntryException(sequence, null);
        }
        catch (JsonException ex)
        {
            throw new CorruptEntryException(sequence, ex);
        }
    }

    private readonly struct RawRow(long sequence, string previousHash, string hash, string entryJson)
    {
        public long Sequence { get; } = sequence;
        public string PreviousHash { get; } = previousHash;
        public string Hash { get; } = hash;
        public string EntryJson { get; } = entryJson;
    }

    private sealed class CorruptEntryException : Exception
    {
        public CorruptEntryException(long sequence, Exception? innerException)
            : base("Audit entry JSON is corrupt.", innerException)
        {
            Sequence = sequence;
        }

        public long Sequence { get; }
    }
}
