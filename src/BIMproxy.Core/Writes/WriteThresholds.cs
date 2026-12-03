// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Core.Writes;

/// <summary>
/// Configurable safety thresholds governing automatic confirmation prompts for write operations
/// (docs/adr/0020-write-pipeline.md §3).
/// </summary>
/// <param name="MaxDeleteWithoutConfirm">Maximum number of elements deleted without asking for confirmation (default 50).</param>
/// <param name="MaxModifyWithoutConfirm">Maximum number of elements modified without upgrading to Destructive and asking for confirmation (default 500).</param>
/// <param name="CumulativeWindowMinutes">
/// Length of the rolling per-document window (default 10 minutes) whose deletions and modifications are added to the plan of a
/// call before the thresholds are applied, so splitting a big change into many calls still asks for confirmation (ADR 0020 §3).
/// </param>
public sealed record WriteThresholds(
    int MaxDeleteWithoutConfirm = WriteThresholds.DefaultMaxDeleteWithoutConfirm,
    int MaxModifyWithoutConfirm = WriteThresholds.DefaultMaxModifyWithoutConfirm,
    int CumulativeWindowMinutes = WriteThresholds.DefaultCumulativeWindowMinutes)
{
    /// <summary>Default maximum deletions allowed without confirmation.</summary>
    public const int DefaultMaxDeleteWithoutConfirm = 50;

    /// <summary>Default maximum modifications allowed without upgrading to Destructive and asking for confirmation.</summary>
    public const int DefaultMaxModifyWithoutConfirm = 500;

    /// <summary>Default length of the cumulative window, in minutes.</summary>
    public const int DefaultCumulativeWindowMinutes = 10;

    /// <summary>Gets the default safety thresholds.</summary>
    public static WriteThresholds Default { get; } = new();

    /// <summary>Gets the cumulative window as a time span.</summary>
    public System.TimeSpan CumulativeWindow => System.TimeSpan.FromMinutes(CumulativeWindowMinutes);

    /// <summary>Validates and creates a <see cref="WriteThresholds"/> instance (all values must be positive integers).</summary>
    /// <param name="maxDeleteWithoutConfirm">Delete threshold (&gt;= 1).</param>
    /// <param name="maxModifyWithoutConfirm">Modify threshold (&gt;= 1).</param>
    /// <param name="thresholds">The validated thresholds when valid.</param>
    /// <param name="cumulativeWindowMinutes">Cumulative window in minutes (&gt;= 1).</param>
    /// <returns>True when all values are positive integers.</returns>
    public static bool TryCreate(
        int maxDeleteWithoutConfirm,
        int maxModifyWithoutConfirm,
        out WriteThresholds? thresholds,
        int cumulativeWindowMinutes = DefaultCumulativeWindowMinutes)
    {
        if (maxDeleteWithoutConfirm < 1 || maxModifyWithoutConfirm < 1 || cumulativeWindowMinutes < 1)
        {
            thresholds = null;
            return false;
        }

        thresholds = new WriteThresholds(maxDeleteWithoutConfirm, maxModifyWithoutConfirm, cumulativeWindowMinutes);
        return true;
    }
}
