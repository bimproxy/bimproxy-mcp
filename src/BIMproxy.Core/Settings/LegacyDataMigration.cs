// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Threading;
using BIMproxy.Contracts;

namespace BIMproxy.Core.Settings;

/// <summary>Outcome of <see cref="LegacyDataMigration.Run()"/>.</summary>
public enum LegacyMigrationStatus
{
    /// <summary>No folder of the former product name exists: nothing to do.</summary>
    NoLegacyData,

    /// <summary>The marker file already exists: the migration was done before.</summary>
    AlreadyMigrated,

    /// <summary>The data was copied and the marker was written.</summary>
    Migrated,

    /// <summary>At least one copy failed; no marker was written, the next start tries again.</summary>
    Failed,

    /// <summary>The data folder is moved by <c>BIMPROXY_DATA_DIR</c>: the user's legacy data stays out of it.</summary>
    Skipped,
}

/// <summary>Result of a migration run.</summary>
public sealed record LegacyMigrationResult(LegacyMigrationStatus Status, int CopiedFiles, IReadOnlyList<string> Problems);

/// <summary>
/// One-time copy of the user data of the former product folder (<c>%LOCALAPPDATA%\BIMnode</c>) into the current one
/// (<c>%LOCALAPPDATA%\BIMproxy</c>): settings, UI preferences, privacy tables and the audit journal.
/// </summary>
[SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Migration must never block start-up; the exception type is reported.")]
public static class LegacyDataMigration
{
    // Legacy name: persisted by installs that already migrated.
    /// <summary>Name of the marker file written in the new folder once the migration is done.</summary>
    public const string MarkerFileName = "migrated-from-bimnode";

    // Legacy folder under %LOCALAPPDATA%, read only to migrate.
    private const string LegacyFolderName = "BIMnode";
    private const string MutexName = "BIMproxy.LegacyDataMigration";
    private static readonly string[] FileNames = ["settings.json", "ui.json"];
    private static readonly string[] DirectoryNames = ["privacy", "audit"];

    /// <summary>Gets the default folder of the former product name.</summary>
    public static string DefaultLegacyRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        LegacyFolderName);

    /// <summary>Runs the migration with the default folders; skipped when the data folder is moved.</summary>
    public static LegacyMigrationResult Run() => BimproxyPaths.IsDataRootOverridden
        ? new LegacyMigrationResult(LegacyMigrationStatus.Skipped, 0, [])
        : Run(DefaultLegacyRoot, BimproxyPaths.DefaultDataRoot);

    /// <summary>Runs the migration between two folders (used by tests).</summary>
    public static LegacyMigrationResult Run(string legacyRoot, string currentRoot)
    {
        var problems = new List<string>();
        Mutex? mutex = null;
        bool owned = false;
        try
        {
            mutex = new Mutex(false, MutexName + "." + StableSuffix(currentRoot));
            try
            {
                owned = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                // Previous owner died mid-migration: this process owns the mutex and the copy is idempotent.
                owned = true;
            }
            if (!owned)
            {
                problems.Add("MutexTimeout");
                return new LegacyMigrationResult(LegacyMigrationStatus.Failed, 0, problems);
            }
            return RunLocked(legacyRoot, currentRoot, problems);
        }
        catch (Exception ex)
        {
            problems.Add(ex.GetType().Name);
            return new LegacyMigrationResult(LegacyMigrationStatus.Failed, 0, problems);
        }
        finally
        {
            if (mutex is not null)
            {
                if (owned)
                {
                    mutex.ReleaseMutex();
                }
                mutex.Dispose();
            }
        }
    }

    private static LegacyMigrationResult RunLocked(string legacyRoot, string currentRoot, List<string> problems)
    {
        string marker = Path.Combine(currentRoot, MarkerFileName);
        if (File.Exists(marker))
        {
            return new LegacyMigrationResult(LegacyMigrationStatus.AlreadyMigrated, 0, problems);
        }
        if (!Directory.Exists(legacyRoot))
        {
            return new LegacyMigrationResult(LegacyMigrationStatus.NoLegacyData, 0, problems);
        }

        Directory.CreateDirectory(currentRoot);
        int copied = 0;
        foreach (string name in FileNames)
        {
            copied += CopyFile(Path.Combine(legacyRoot, name), Path.Combine(currentRoot, name), problems);
        }
        foreach (string name in DirectoryNames)
        {
            copied += CopyDirectory(Path.Combine(legacyRoot, name), Path.Combine(currentRoot, name), problems);
        }

        if (problems.Count > 0)
        {
            return new LegacyMigrationResult(LegacyMigrationStatus.Failed, copied, problems);
        }

        try
        {
            File.WriteAllText(marker, "Copied from the former product folder.");
        }
        catch (Exception ex)
        {
            problems.Add(ex.GetType().Name);
            return new LegacyMigrationResult(LegacyMigrationStatus.Failed, copied, problems);
        }
        return new LegacyMigrationResult(LegacyMigrationStatus.Migrated, copied, problems);
    }

    private static int CopyDirectory(string source, string target, List<string> problems)
    {
        if (!Directory.Exists(source))
        {
            return 0;
        }
        int copied = 0;
        try
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source))
            {
                copied += CopyFile(file, Path.Combine(target, Path.GetFileName(file)), problems);
            }
            foreach (string directory in Directory.GetDirectories(source))
            {
                copied += CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)), problems);
            }
        }
        catch (Exception ex)
        {
            problems.Add(ex.GetType().Name);
        }
        return copied;
    }

    private static int CopyFile(string source, string target, List<string> problems)
    {
        try
        {
            if (!File.Exists(source) || File.Exists(target))
            {
                return 0;
            }
            File.Copy(source, target, overwrite: false);
            return 1;
        }
        catch (Exception ex)
        {
            problems.Add(ex.GetType().Name);
            return 0;
        }
    }

    private static string StableSuffix(string path)
    {
        // Short deterministic part so tests with different temp folders do not block each other.
        unchecked
        {
            int hash = 17;
            foreach (char c in path.ToUpperInvariant())
            {
                hash = (hash * 31) + c;
            }
            return hash.ToString("x", CultureInfo.InvariantCulture);
        }
    }
}
