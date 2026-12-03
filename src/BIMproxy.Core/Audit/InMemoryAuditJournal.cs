// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Audit;

/// <summary>
/// In-memory journal with the same chaining semantics as the persistent one.
/// Used in tests; the SQLite journal is the production implementation (docs/adr/0009-audit-journal.md).
/// </summary>
public sealed class InMemoryAuditJournal : IAuditJournal
{
    private readonly List<AuditRecord> _records = [];
    private readonly object _gate = new();

    /// <inheritdoc />
    public AuditRecord Append(AuditEntry entry)
    {
        lock (_gate)
        {
            AuditRecord? last = _records.Count == 0 ? null : _records[_records.Count - 1];
            AuditRecord record = AuditHashChain.Chain(last, entry);
            _records.Add(record);
            return record;
        }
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
            var result = new List<AuditRecord>(Math.Min(count, _records.Count));
            for (int i = _records.Count - 1; i >= 0 && result.Count < count; i--)
            {
                result.Add(_records[i]);
            }

            return result;
        }
    }

    /// <summary>Returns all records in order (for verification).</summary>
    /// <returns>A snapshot of the records.</returns>
    public IReadOnlyList<AuditRecord> Snapshot()
    {
        lock (_gate)
        {
            return _records.ToArray();
        }
    }
}
