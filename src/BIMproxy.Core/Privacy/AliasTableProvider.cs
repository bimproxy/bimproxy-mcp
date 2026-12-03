// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Core.Privacy;

/// <summary>Gives the alias table of a project, so that aliases are stable for a project across sessions.</summary>
public interface IAliasTableProvider
{
    /// <summary>Gets (loading it lazily) the table of a project.</summary>
    /// <param name="projectKey">Project key (Revit document creation GUID).</param>
    /// <returns>The table.</returns>
    AliasTable GetTable(string projectKey);

    /// <summary>Deletes the stored table of a project and forgets it in memory.</summary>
    /// <param name="projectKey">Project key.</param>
    void Purge(string projectKey);

    /// <summary>Writes every pending change now.</summary>
    void Flush();
}

/// <summary>
/// Alias tables stored per project in <c>%LOCALAPPDATA%\BIMproxy\privacy\{key}.bin</c>, encrypted with DPAPI for the current
/// Windows user (<see cref="ProtectedData"/>, fixed BIMproxy entropy). Saved atomically (temporary file then replace) at most
/// once per second after a change, and on <see cref="Flush"/>/<see cref="Dispose"/>. A corrupt or undecryptable file is kept
/// as <c>.corrupt</c> and a new table starts. Never logs values, aliases or the mapping.
/// </summary>
public sealed partial class DpapiAliasTableProvider : IAliasTableProvider, IDisposable
{
    /// <summary>Delay between a change and its save.</summary>
    public static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BIMproxy.AliasTable.v1");

    private readonly string _directory;
    private readonly ILogger _logger;
    private readonly TimeSpan _saveDelay;
    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="DpapiAliasTableProvider"/> class.</summary>
    /// <param name="directory">Storage folder (created if missing).</param>
    /// <param name="logger">Logger (never receives values).</param>
    /// <param name="saveDelay">Debounce delay; <see cref="SaveDelay"/> when null.</param>
    public DpapiAliasTableProvider(string directory, ILogger<DpapiAliasTableProvider> logger, TimeSpan? saveDelay = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _saveDelay = saveDelay ?? SaveDelay;
    }

    /// <summary>Gets the default storage folder: <c>%LOCALAPPDATA%\BIMproxy\privacy</c>.</summary>
    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BIMproxy",
        "privacy");

    /// <inheritdoc />
    public AliasTable GetTable(string projectKey)
    {
        string key = ValidateKey(projectKey);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_slots.TryGetValue(key, out Slot? existing))
            {
                return existing.Table;
            }

            AliasTable table = Load(key);
            var slot = new Slot(key, table);
            slot.Timer = new Timer(static state => ((Slot)state!).Owner!.SaveSlotSafely((Slot)state!), slot, Timeout.Infinite, Timeout.Infinite);
            slot.Owner = this;
            table.Changed += (_, _) => ScheduleSave(slot);
            _slots[key] = slot;
            return table;
        }
    }

    /// <inheritdoc />
    public void Purge(string projectKey)
    {
        string key = ValidateKey(projectKey);
        Slot? slot;
        lock (_gate)
        {
            _ = _slots.TryGetValue(key, out slot);
        }

        if (slot is null)
        {
            DeleteFiles(key);
        }
        else
        {
            // Same lock order as SaveSlot (slot, then gate): a save in progress finishes before the files are deleted,
            // and a later one sees Purged and writes nothing.
            lock (slot)
            {
                lock (_gate)
                {
                    slot.Timer?.Dispose();
                    slot.Purged = true;
                    _ = _slots.Remove(key);
                }

                DeleteFiles(key);
            }
        }

        LogPurged(_logger, key);
    }

    /// <inheritdoc />
    public void Flush()
    {
        Slot[] slots;
        lock (_gate)
        {
            slots = [.. _slots.Values];
        }

        foreach (Slot slot in slots)
        {
            SaveSlot(slot);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Flush();
        lock (_gate)
        {
            foreach (Slot slot in _slots.Values)
            {
                slot.Timer?.Dispose();
            }

            _slots.Clear();
            _disposed = true;
        }
    }

    private void DeleteFiles(string key)
    {
        TryDelete(PathOf(key));
        TryDelete(PathOf(key) + ".tmp");
    }

    internal string PathOf(string key) => Path.Combine(_directory, key + ".bin");

    private static string ValidateKey(string projectKey)
    {
        if (string.IsNullOrWhiteSpace(projectKey))
        {
            throw new ArgumentException("The project key cannot be empty.", nameof(projectKey));
        }

        // Keys become file names: only letters, digits and dashes (a GUID or a hash).
        foreach (char c in projectKey)
        {
            if (!(c is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-'))
            {
                throw new ArgumentException("The project key contains invalid characters.", nameof(projectKey));
            }
        }

        return projectKey.ToLowerInvariant();
    }

    private AliasTable Load(string key)
    {
        string path = PathOf(key);
        if (!File.Exists(path))
        {
            return new AliasTable();
        }

        try
        {
            byte[] encrypted = File.ReadAllBytes(path);
            byte[] json = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            StoredTable? stored = JsonSerializer.Deserialize(json, AliasStoreJsonContext.Default.StoredTable);
            if (stored is null || stored.Version != 1 || stored.Entries is null)
            {
                throw new InvalidDataException("Unsupported alias table format.");
            }

            AliasTable table = AliasTable.Import(stored.Entries);
            LogLoaded(_logger, key, table.Count);
            return table;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Never the content: only the key and the exception type.
            LogCorrupt(_logger, key, ex.GetType().Name);
            KeepCorrupt(path);
            return new AliasTable();
        }
    }

    private void KeepCorrupt(string path)
    {
        try
        {
            string target = path + ".corrupt";
            if (File.Exists(target))
            {
                target = path + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".corrupt";
            }

            File.Move(path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogKeepCorruptFailed(_logger, ex.GetType().Name);
        }
    }

    private void ScheduleSave(Slot slot)
    {
        lock (_gate)
        {
            if (_disposed || slot.Purged || slot.SavePending)
            {
                return;
            }

            slot.SavePending = true;
            _ = slot.Timer?.Change(_saveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    // Timer callback: an exception escaping a timer thread would end the process, so any failure is logged (type only).
    private void SaveSlotSafely(Slot slot)
    {
        try
        {
            SaveSlot(slot);
        }
#pragma warning disable CA1031 // A background save must never throw: the next change schedules a new one.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogSaveFailed(_logger, slot.Key, ex.GetType().Name);
        }
    }

    private void SaveSlot(Slot slot)
    {
        lock (slot)
        {
            lock (_gate)
            {
                if (slot.Purged)
                {
                    return;
                }

                slot.SavePending = false;
            }

            int version = slot.Table.Version;
            if (version == slot.SavedVersion)
            {
                return;
            }

            try
            {
                var stored = new StoredTable(1, slot.Table.Export());
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(stored, AliasStoreJsonContext.Default.StoredTable);
                byte[] encrypted = ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser);
                Array.Clear(json, 0, json.Length);

                _ = Directory.CreateDirectory(_directory);
                string path = PathOf(slot.Key);
                string temporary = path + ".tmp";
                File.WriteAllBytes(temporary, encrypted);

                // Purged while the temporary file was written: drop it, never resurrect a purged table.
                bool purged;
                lock (_gate)
                {
                    purged = slot.Purged;
                }

                if (purged)
                {
                    TryDelete(temporary);
                    return;
                }

                if (File.Exists(path))
                {
                    File.Replace(temporary, path, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(temporary, path);
                }

                slot.SavedVersion = version;
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                LogSaveFailed(_logger, slot.Key, ex.GetType().Name);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a file that cannot be deleted now is retried by the next purge.
            _ = ex;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(DpapiAliasTableProvider));
        }
    }

    [LoggerMessage(EventId = 2101, Level = LogLevel.Information, Message = "Alias table {ProjectKey} loaded ({Count} aliases).")]
    private static partial void LogLoaded(ILogger logger, string projectKey, int count);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Warning, Message = "Alias table {ProjectKey} could not be read ({ErrorType}); kept as .corrupt, a new table starts.")]
    private static partial void LogCorrupt(ILogger logger, string projectKey, string errorType);

    [LoggerMessage(EventId = 2103, Level = LogLevel.Warning, Message = "Alias table {ProjectKey} could not be saved ({ErrorType}).")]
    private static partial void LogSaveFailed(ILogger logger, string projectKey, string errorType);

    [LoggerMessage(EventId = 2104, Level = LogLevel.Warning, Message = "A corrupt alias table could not be renamed ({ErrorType}).")]
    private static partial void LogKeepCorruptFailed(ILogger logger, string errorType);

    [LoggerMessage(EventId = 2105, Level = LogLevel.Information, Message = "Alias table {ProjectKey} purged.")]
    private static partial void LogPurged(ILogger logger, string projectKey);

    private sealed class Slot(string key, AliasTable table)
    {
        public string Key { get; } = key;

        public AliasTable Table { get; } = table;

        public Timer? Timer { get; set; }

        public DpapiAliasTableProvider? Owner { get; set; }

        public bool SavePending { get; set; }

        public bool Purged { get; set; }

        public int SavedVersion { get; set; } = table.Version;
    }
}

/// <summary>Persisted form of an alias table.</summary>
/// <param name="Version">Format version (1).</param>
/// <param name="Entries">Aliases and values.</param>
internal sealed record StoredTable(int Version, IReadOnlyList<AliasEntry> Entries);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StoredTable))]
internal sealed partial class AliasStoreJsonContext : JsonSerializerContext;
