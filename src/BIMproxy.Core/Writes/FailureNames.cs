// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Writes;

/// <summary>
/// Names of Revit failures (<c>Class.Member</c> of <c>BuiltInFailures</c>), keyed by failure GUID. The add-in builds the
/// table once per session by reflection and passes it as data.
/// </summary>
public sealed class FailureNames
{
    /// <summary>A table with no name.</summary>
    public static readonly FailureNames Empty = new([]);

    private readonly Dictionary<Guid, string> _byId;
    private readonly Dictionary<string, string> _byName;

    /// <summary>Initializes a new instance; when two names share a GUID the first one wins.</summary>
    public FailureNames(IEnumerable<KeyValuePair<Guid, string>> entries)
    {
        if (entries is null)
        {
            throw new ArgumentNullException(nameof(entries));
        }

        _byId = [];
        _byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<Guid, string> entry in entries)
        {
            if (_byId.ContainsKey(entry.Key) || _byName.ContainsKey(entry.Value))
            {
                continue;
            }

            _byId[entry.Key] = entry.Value;
            _byName[entry.Value] = entry.Value;
        }
    }

    /// <summary>Gets the number of named failures.</summary>
    public int Count => _byId.Count;

    /// <summary>Returns the name of a failure, or null when it has none (a failure of another add-in).</summary>
    public string? NameOf(Guid failureId) => _byId.TryGetValue(failureId, out string? name) ? name : null;

    /// <summary>Returns the canonical spelling of a name (case is ignored), or null when the name is unknown.</summary>
    public string? Canonical(string name) => name is not null && _byName.TryGetValue(name.Trim(), out string? canonical) ? canonical : null;

    /// <summary>Returns the known names closest to <paramref name="name"/>, best first.</summary>
    public IReadOnlyList<string> Closest(string name, int count)
    {
        string wanted = (name ?? string.Empty).Trim();
        return _byId.Values
            .Select(candidate => (Name: candidate, Distance: Distance(wanted, candidate)))
            .OrderBy(static pair => pair.Distance)
            .ThenBy(static pair => pair.Name, StringComparer.Ordinal)
            .Take(count)
            .Select(static pair => pair.Name)
            .ToArray();
    }

    // A name that matches the member part alone ("RoomsInSameRegionRooms") counts as close as the full name.
    private static int Distance(string wanted, string candidate)
    {
        int dot = candidate.IndexOf('.');
        int full = Levenshtein(wanted, candidate);
        return dot < 0 ? full : Math.Min(full, Levenshtein(wanted, candidate.Substring(dot + 1)));
    }

    private static int Levenshtein(string a, string b)
    {
        int[] previous = new int[b.Length + 1];
        int[] current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = char.ToUpperInvariant(a[i - 1]) == char.ToUpperInvariant(b[j - 1]) ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
