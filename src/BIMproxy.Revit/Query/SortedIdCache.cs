// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BIMproxy.Core.Query;

namespace BIMproxy.Revit.Query;

/// <summary>Small bounded cache of sorted candidate ids.</summary>
internal sealed class SortedIdCache
{
    private const int MaxEntries = 4;
    private const int MaxIdsPerEntry = 400_000;

    private readonly object _gate = new();
    private readonly List<(string Key, SortedIdEntry Entry)> _entries = [];

    /// <summary>Builds the cache key of a query at a model version; paging and projected fields are not part of it.</summary>
    public static string KeyOf(string modelVersion, ValidatedElementQuery query)
    {
        var key = new StringBuilder(modelVersion);
        _ = key.Append('|').Append(string.Join(",", query.Categories));
        _ = key.Append('|').Append(string.Join(",", query.Classes.Select(c => c.Name)));
        _ = key.Append('|').Append(query.FamilyName).Append('|').Append(query.TypeName);
        _ = key.Append('|').Append(query.LevelId).Append('|').Append(query.ViewId).Append('|').Append(query.IncludeTypes).Append('|').Append(query.DesignOptionId);
        _ = key.Append("|w").Append(query.WorksetId).Append("|p").Append(query.PhaseId).Append(query.PhaseStatus);
        if (query.BoundingBox is { } box)
        {
            _ = key.Append("|box:").Append(box.MinX.ToString("R", CultureInfo.InvariantCulture));
            foreach (double value in new[] { box.MinY, box.MinZ, box.MaxX, box.MaxY, box.MaxZ })
            {
                _ = key.Append(',').Append(value.ToString("R", CultureInfo.InvariantCulture));
            }

            _ = key.Append(',').Append((int)box.Mode);
        }

        foreach (ValidatedParameterFilter filter in query.ParameterFilters)
        {
            _ = key.Append("|f:").Append(filter.RawParameter.Length).Append(':').Append(filter.RawParameter).Append(':').Append((int)filter.Op).Append(':').Append((int)filter.Value.Kind).Append(':');
            if (filter.Value.TryAsString(out string text))
            {
                _ = key.Append(text.Length).Append(':').Append(text);
            }
            else if (filter.Value.TryAsInt64(out long whole))
            {
                _ = key.Append(whole.ToString(CultureInfo.InvariantCulture));
            }
            else if (filter.Value.TryAsDouble(out double real))
            {
                _ = key.Append(real.ToString("R", CultureInfo.InvariantCulture));
            }
            else
            {
                _ = key.Append(filter.Value.TryAsInt32(out int flag) ? flag.ToString(CultureInfo.InvariantCulture) : "-");
            }
        }

        return key.ToString();
    }

    /// <summary>Looks an entry up.</summary>
    public bool TryGet(string key, out SortedIdEntry entry)
    {
        lock (_gate)
        {
            foreach ((string entryKey, SortedIdEntry candidate) in _entries)
            {
                if (string.Equals(entryKey, key, StringComparison.Ordinal))
                {
                    entry = candidate;
                    return true;
                }
            }
        }

        entry = null!;
        return false;
    }

    /// <summary>Adds an entry, dropping the oldest ones; lists that are too large are not kept.</summary>
    public void Add(string key, SortedIdEntry entry)
    {
        if (entry.Ids.Count > MaxIdsPerEntry)
        {
            return;
        }

        // Entries of another model version can never be used again.
        lock (_gate)
        {
            _ = _entries.RemoveAll(e => !string.Equals(e.Entry.Version, entry.Version, StringComparison.Ordinal) || string.Equals(e.Key, key, StringComparison.Ordinal));
            _entries.Add((key, entry));
            while (_entries.Count > MaxEntries)
            {
                _entries.RemoveAt(0);
            }
        }
    }
}
