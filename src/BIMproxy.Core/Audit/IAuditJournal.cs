// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace BIMproxy.Core.Audit;

/// <summary>Append-only audit journal.</summary>
public interface IAuditJournal
{
    /// <summary>Appends an entry and returns the stored, chained record.</summary>
    AuditRecord Append(AuditEntry entry);

    /// <summary>Returns the most recent records, newest first.</summary>
    /// <param name="count">Maximum number of records</param>
    /// <returns>The records</returns>
    IReadOnlyList<AuditRecord> GetRecent(int count);
}
