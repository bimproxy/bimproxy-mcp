// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Audit.Sqlite;

/// <summary>
/// Raised when the persistent SQLite audit journal cannot be opened or initialized (locked, corrupted,
/// missing permissions, or unsupported schema version).
/// </summary>
public sealed class AuditJournalUnavailableException : Exception
{
    /// <summary>Initializes a new instance.</summary>
    public AuditJournalUnavailableException()
        : base("The persistent audit journal could not be opened.")
    {
    }

    /// <summary>Initializes a new instance with a message.</summary>
    /// <param name="message">Description of why the journal is unavailable.</param>
    public AuditJournalUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance with a message and inner exception.</summary>
    /// <param name="message">Description of why the journal is unavailable.</param>
    /// <param name="innerException">The underlying failure.</param>
    public AuditJournalUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
