// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using BIMproxy.Core.Audit;
using Microsoft.Data.Sqlite;

namespace BIMproxy.Audit.Sqlite;

/// <summary>Reads the <c>entries</c> and <c>audit_checkpoint</c> tables of an audit journal connection.</summary>
internal static class AuditEntryReader
{
    /// <summary>The last purged record, or the genesis hash when nothing was ever purged.</summary>
    public static (long Sequence, string Hash) ReadCheckpoint(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT sequence, hash FROM audit_checkpoint WHERE id = 1;";
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetString(1)) : (0, AuditHashChain.GenesisHash);
    }

    public static AuditRecord? ReadLastRecord(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT sequence, previous_hash, hash, entry_json " +
            "FROM entries " +
            "ORDER BY sequence DESC " +
            "LIMIT 1;";
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return ReadRecord(reader);
    }

    /// <summary>Streams every record in sequence order, in pages; an unreadable entry throws <see cref="CorruptEntryException"/>.</summary>
    public static IEnumerable<AuditRecord> StreamAllRecords(SqliteConnection connection, int pageSize)
    {
        long? afterSequence = null;
        var page = new List<RawRow>(pageSize);

        while (true)
        {
            page.Clear();
            using (SqliteCommand command = connection.CreateCommand())
            {
                if (afterSequence is null)
                {
                    command.CommandText =
                        "SELECT sequence, previous_hash, hash, entry_json " +
                        "FROM entries " +
                        "ORDER BY sequence ASC " +
                        "LIMIT $limit;";
                }
                else
                {
                    command.CommandText =
                        "SELECT sequence, previous_hash, hash, entry_json " +
                        "FROM entries " +
                        "WHERE sequence > $after " +
                        "ORDER BY sequence ASC " +
                        "LIMIT $limit;";
                    command.Parameters.AddWithValue("$after", afterSequence.Value);
                }

                command.Parameters.AddWithValue("$limit", pageSize);

                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    page.Add(new RawRow(
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3)));
                }
            }

            foreach (RawRow row in page)
            {
                afterSequence = row.Sequence;
                AuditEntry entry = DeserializeEntryOrThrowCorrupt(row.Sequence, row.EntryJson);
                yield return new AuditRecord(row.Sequence, row.PreviousHash, row.Hash, entry);
            }

            if (page.Count < pageSize)
            {
                yield break;
            }
        }
    }

    public static AuditRecord ReadRecord(SqliteDataReader reader)
    {
        long sequence = reader.GetInt64(0);
        string previousHash = reader.GetString(1);
        string hash = reader.GetString(2);
        string entryJson = reader.GetString(3);
        AuditEntry? entry = JsonSerializer.Deserialize(entryJson, SqliteAuditJsonContext.Default.AuditEntry);
        if (entry is null)
        {
            throw new JsonException($"Audit entry at sequence {sequence.ToString(CultureInfo.InvariantCulture)} deserialized to null.");
        }

        return new AuditRecord(sequence, previousHash, hash, entry);
    }

    private static AuditEntry DeserializeEntryOrThrowCorrupt(long sequence, string entryJson)
    {
        try
        {
            AuditEntry? entry = JsonSerializer.Deserialize(entryJson, SqliteAuditJsonContext.Default.AuditEntry);
            return entry ?? throw new CorruptEntryException(sequence, null);
        }
        catch (JsonException ex)
        {
            throw new CorruptEntryException(sequence, ex);
        }
    }

    // A page is read whole before its JSON is parsed, so no reader stays open while the caller consumes records.
    private readonly struct RawRow(long sequence, string previousHash, string hash, string entryJson)
    {
        public long Sequence { get; } = sequence;
        public string PreviousHash { get; } = previousHash;
        public string Hash { get; } = hash;
        public string EntryJson { get; } = entryJson;
    }
}
