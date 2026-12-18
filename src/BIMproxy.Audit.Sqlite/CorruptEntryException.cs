// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Audit.Sqlite;

/// <summary>An audit entry whose stored JSON cannot be read back.</summary>
internal sealed class CorruptEntryException : Exception
{
    public CorruptEntryException(long sequence, Exception? innerException)
        : base("Audit entry JSON is corrupt.", innerException)
    {
        Sequence = sequence;
    }

    public long Sequence { get; }
}
