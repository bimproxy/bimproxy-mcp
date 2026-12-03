// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace BIMproxy.Core.Audit;

/// <summary>
/// Append-only audit journal. Implementations must be thread-safe and must never update or delete a record
/// (purge by retention is a separate, audited operation).
/// </summary>
public interface IAuditJournal
{
    /// <summary>Appends an entry and returns the stored, chained record.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The stored record.</returns>
    AuditRecord Append(AuditEntry entry);

    /// <summary>Returns the most recent records, newest first.</summary>
    /// <param name="count">Maximum number of records.</param>
    /// <returns>The records.</returns>
    IReadOnlyList<AuditRecord> GetRecent(int count);
}
