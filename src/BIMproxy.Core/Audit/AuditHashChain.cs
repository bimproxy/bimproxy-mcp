// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BIMproxy.Core.Audit;

/// <summary>
/// Hash chain of the audit journal: each record hashes the previous hash, its sequence and its canonical entry,
/// so any modification, deletion or reordering of a past record is detected by <see cref="Verify(IEnumerable{AuditRecord})"/>.
/// </summary>
public static class AuditHashChain
{
    /// <summary>Hash used as "previous hash" of the first record.</summary>
    public static readonly string GenesisHash = new('0', 64);

    /// <summary>Creates the record following <paramref name="previous"/>.</summary>
    /// <param name="previous">The last stored record, or null for the first one.</param>
    /// <param name="entry">The entry to append.</param>
    /// <returns>The chained record.</returns>
    public static AuditRecord Chain(AuditRecord? previous, AuditEntry entry)
    {
        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        long sequence = previous is null ? 1 : previous.Sequence + 1;
        string previousHash = previous?.Hash ?? GenesisHash;
        return new AuditRecord(sequence, previousHash, ComputeHash(sequence, previousHash, entry), entry);
    }

    /// <summary>Verifies a sequence of records read from storage, in order.</summary>
    /// <param name="records">The records, ordered by sequence.</param>
    /// <returns>The sequence number of the first invalid record, or null when the chain is intact.</returns>
    public static long? Verify(IEnumerable<AuditRecord> records) => Verify(records, 0, GenesisHash);

    /// <summary>
    /// Verifies a sequence of records that starts after a retention purge: the first record must follow the
    /// purge checkpoint (the sequence and hash of the last record that was removed).
    /// </summary>
    /// <param name="records">The records, ordered by sequence.</param>
    /// <param name="checkpointSequence">Sequence of the last removed record (0 when nothing was purged).</param>
    /// <param name="checkpointHash">Hash of the last removed record (<see cref="GenesisHash"/> when nothing was purged).</param>
    /// <returns>The sequence number of the first invalid record, or null when the chain is intact.</returns>
    public static long? Verify(IEnumerable<AuditRecord> records, long checkpointSequence, string checkpointHash)
    {
        if (records is null)
        {
            throw new ArgumentNullException(nameof(records));
        }

        if (checkpointHash is null)
        {
            throw new ArgumentNullException(nameof(checkpointHash));
        }

        long expectedSequence = checkpointSequence + 1;
        string expectedPrevious = checkpointHash;
        foreach (AuditRecord record in records)
        {
            if (record.Sequence != expectedSequence
                || !string.Equals(record.PreviousHash, expectedPrevious, StringComparison.Ordinal)
                || !string.Equals(record.Hash, ComputeHash(record.Sequence, record.PreviousHash, record.Entry), StringComparison.Ordinal))
            {
                return record.Sequence;
            }

            expectedSequence++;
            expectedPrevious = record.Hash;
        }

        return null;
    }

    private static string ComputeHash(long sequence, string previousHash, AuditEntry entry)
    {
        byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(entry, AuditJsonContext.Default.AuditEntry);
        byte[] header = Encoding.UTF8.GetBytes(previousHash + "|" + sequence.ToString(CultureInfo.InvariantCulture) + "|");
        byte[] payload = new byte[header.Length + canonical.Length];
        Buffer.BlockCopy(header, 0, payload, 0, header.Length);
        Buffer.BlockCopy(canonical, 0, payload, header.Length, canonical.Length);

        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(payload);
        var builder = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
        {
            builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}

/// <summary>Canonical JSON of audit entries (fixed property order from the source generator, no indentation).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false)]
[JsonSerializable(typeof(AuditEntry))]
internal sealed partial class AuditJsonContext : JsonSerializerContext;
