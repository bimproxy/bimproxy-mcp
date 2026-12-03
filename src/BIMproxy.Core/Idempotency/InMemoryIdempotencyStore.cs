// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Idempotency;

/// <summary>Thread-safe in-memory <see cref="IIdempotencyStore"/> used by the MCP server and tests.</summary>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    /// <summary>Default maximum number of records kept.</summary>
    public const int DefaultMaxEntries = 1000;

    /// <summary>Default maximum total size of the stored results, in characters.</summary>
    public const long DefaultMaxTotalChars = 16L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, IdempotencyRecord> _records = new(StringComparer.Ordinal);
    private readonly int _maxEntries;
    private readonly long _maxTotalChars;
    private long _totalChars;

    /// <summary>Initializes a new instance with the default caps.</summary>
    public InMemoryIdempotencyStore()
        : this(DefaultMaxEntries, DefaultMaxTotalChars)
    {
    }

    /// <summary>Initializes a new instance.</summary>
    /// <param name="maxEntries">Maximum number of records; the oldest are evicted first.</param>
    /// <param name="maxTotalChars">Maximum total size of the stored results in characters; the oldest are evicted first.</param>
    public InMemoryIdempotencyStore(int maxEntries, long maxTotalChars)
    {
        if (maxEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries));
        }

        if (maxTotalChars < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalChars));
        }

        _maxEntries = maxEntries;
        _maxTotalChars = maxTotalChars;
    }

    /// <summary>Gets the number of records currently stored.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _records.Count;
            }
        }
    }

    /// <inheritdoc />
    public IdempotencyRecord? TryGet(string key, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        lock (_gate)
        {
            if (!_records.TryGetValue(key, out IdempotencyRecord? record))
            {
                return null;
            }

            if (record.ExpiresAtUtc <= nowUtc)
            {
                Remove(key);
                return null;
            }

            return record;
        }
    }

    /// <inheritdoc />
    public void Put(IdempotencyRecord record)
    {
        if (record is null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        lock (_gate)
        {
            _ = PurgeExpiredLocked(record.CreatedAtUtc);
            Remove(record.Key);
            _records[record.Key] = record;
            _totalChars += record.ResultJson.Length;
            while (_records.Count > 1 && (_records.Count > _maxEntries || _totalChars > _maxTotalChars))
            {
                string? oldest = null;
                DateTimeOffset oldestAt = DateTimeOffset.MaxValue;
                foreach (KeyValuePair<string, IdempotencyRecord> pair in _records)
                {
                    if (!string.Equals(pair.Key, record.Key, StringComparison.Ordinal) && pair.Value.CreatedAtUtc <= oldestAt)
                    {
                        oldest = pair.Key;
                        oldestAt = pair.Value.CreatedAtUtc;
                    }
                }

                if (oldest is null)
                {
                    break;
                }

                Remove(oldest);
            }
        }
    }

    /// <inheritdoc />
    public int PurgeExpired(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            return PurgeExpiredLocked(nowUtc);
        }
    }

    private int PurgeExpiredLocked(DateTimeOffset nowUtc)
    {
        var expired = new List<string>();
        foreach (KeyValuePair<string, IdempotencyRecord> pair in _records)
        {
            if (pair.Value.ExpiresAtUtc <= nowUtc)
            {
                expired.Add(pair.Key);
            }
        }

        foreach (string key in expired)
        {
            Remove(key);
        }

        return expired.Count;
    }

    private void Remove(string key)
    {
        if (_records.TryGetValue(key, out IdempotencyRecord? removed))
        {
            _ = _records.Remove(key);
            _totalChars -= removed.ResultJson.Length;
        }
    }
}
