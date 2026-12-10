// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Audit.Sqlite;

/// <summary>Options of <see cref="SqliteAuditJournal"/>.</summary>
public sealed class AuditJournalOptions
{
    /// <summary>The default retention of the journal, in days (ADR 0009).</summary>
    public const int DefaultRetentionDays = 90;

    /// <summary>Gets or sets how many days the entries and the undo records are kept.</summary>
    public int RetentionDays { get; set; } = DefaultRetentionDays;

    /// <summary>Gets or sets a value indicating whether the folder of the journal is restricted to the current user.</summary>
    public bool RestrictFolderToCurrentUser { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the retention purge and the chain verification run on a background
    /// thread right after opening, so that opening never waits for them (Revit startup).
    /// </summary>
    public bool RunMaintenanceInBackground { get; set; } = true;
}

/// <summary>Outcome of the startup verification of the hash chain.</summary>
public enum AuditChainStatus
{
    /// <summary>The verification did not run yet (or was interrupted by closing the journal).</summary>
    NotChecked,

    /// <summary>The verification is running.</summary>
    Checking,

    /// <summary>Every record verifies.</summary>
    Intact,

    /// <summary>
    /// A record was modified, removed or reordered: see <see cref="SqliteAuditJournal.ChainBrokenAtSequence"/>.
    /// </summary>
    Broken,

    /// <summary>The journal could not be read (locked, damaged): nothing can be said about the chain.</summary>
    Unreadable,
}

/// <summary>What a retention purge removed.</summary>
public sealed record AuditPurgeResult(int EntriesRemoved, int UndoRecordsRemoved, bool Skipped);
