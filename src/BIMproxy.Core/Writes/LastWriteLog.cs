// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Writes;

/// <summary>One failure or warning that Revit raised while a BIMproxy write committed.</summary>
/// <param name="Severity">Revit severity name (<c>Warning</c> or <c>Error</c>).</param>
/// <param name="Handled">True when BIMproxy deleted the warning or resolved the failure and the write went on; false when it made the write roll back.</param>
/// <param name="Description">Description given by Revit (model text: filter it before it reaches the AI).</param>
/// <param name="ElementIds">64-bit ids of the elements concerned.</param>
/// <param name="Step">1-based step of an <c>execute_batch</c> the failure belongs to, or null for a write that is not a batch.</param>
public sealed record LastWriteFailure(string Severity, bool Handled, string Description, IReadOnlyList<long> ElementIds, int? Step = null);

/// <summary>What happened in the last BIMproxy write call of the session (dry runs excluded).</summary>
/// <param name="Tool">Tool name.</param>
/// <param name="CallId">Correlation id of the call (as in the audit journal).</param>
/// <param name="DocumentId">Document the write targeted.</param>
/// <param name="AtUtc">When the call ended.</param>
/// <param name="Outcome"><c>applied</c>, <c>failed</c> (nothing applied, see <paramref name="ErrorCode"/>) or <c>cancelled</c>.</param>
/// <param name="ErrorCode">Error code of a failed call, or null.</param>
/// <param name="Failures">Failures and warnings Revit raised, in order.</param>
public sealed record LastWriteReport(
    string Tool,
    string CallId,
    string DocumentId,
    DateTimeOffset AtUtc,
    string Outcome,
    string? ErrorCode,
    IReadOnlyList<LastWriteFailure> Failures);

/// <summary>Remembers the report of the last BIMproxy write of the session, in memory only.</summary>
public sealed class LastWriteLog
{
    /// <summary>Outcome of a write that was applied.</summary>
    public const string Applied = "applied";

    /// <summary>Outcome of a write that failed and changed nothing.</summary>
    public const string Failed = "failed";

    /// <summary>Outcome of a write that was cancelled.</summary>
    public const string Cancelled = "cancelled";

    private readonly object _gate = new();
    private LastWriteReport? _current;

    /// <summary>Gets the report of the last write, or null when there was none since BIMproxy started.</summary>
    public LastWriteReport? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>Replaces the report of the last write.</summary>
    /// <param name="report">The report.</param>
    public void Record(LastWriteReport report)
    {
        if (report is null)
        {
            throw new ArgumentNullException(nameof(report));
        }

        lock (_gate)
        {
            _current = report;
        }
    }
}
