// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Replaces every known sensitive value inside a text with its alias, case- and accent-insensitively,
/// leftmost-longest, without overlapping replacements, through a compiled <see cref="MultiTermMatcher"/>.
/// </summary>
internal static class SensitiveTermReplacer
{
    // One compiled matcher per alias table, rebuilt only when the table version changes.
    private static readonly ConditionalWeakTable<AliasTable, CachedMatcher> Cache = new();

    // Last matcher built from an explicit term list (same list instance → reused).
    private static CachedList? _lastList;

    /// <summary>Replaces the known values of an alias table.</summary>
    /// <param name="text">The text.</param>
    /// <param name="aliases">The alias table.</param>
    /// <returns>The text with aliases.</returns>
    public static string Replace(string text, AliasTable aliases) => Replace(text, aliases, skipAliases: null);

    /// <summary>Replaces the known values of an alias table except those whose alias is in <paramref name="skipAliases"/>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="aliases">The alias table.</param>
    /// <param name="skipAliases">Aliases authorized for one-shot reveal in this response, or null.</param>
    /// <returns>The text with aliases.</returns>
    public static string Replace(string text, AliasTable aliases, ISet<string>? skipAliases)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (aliases is null)
        {
            throw new ArgumentNullException(nameof(aliases));
        }

        return text.Length == 0 ? text : MatcherFor(aliases).Replace(text, skipAliases);
    }

    /// <summary>Replaces the given values (pairs value → alias).</summary>
    /// <param name="text">The text.</param>
    /// <param name="valuesLongestFirst">Pairs (sensitive value, alias); when two values normalize alike, the first wins.</param>
    /// <returns>The text with aliases.</returns>
    public static string Replace(string text, IReadOnlyList<KeyValuePair<string, string>> valuesLongestFirst)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (valuesLongestFirst is null)
        {
            throw new ArgumentNullException(nameof(valuesLongestFirst));
        }

        if (text.Length == 0 || valuesLongestFirst.Count == 0)
        {
            return text;
        }

        CachedList? last = Volatile.Read(ref _lastList);
        if (last is null || !ReferenceEquals(last.Values, valuesLongestFirst))
        {
            last = new CachedList(valuesLongestFirst, MultiTermMatcher.Build(valuesLongestFirst));
            Volatile.Write(ref _lastList, last);
        }

        return last.Matcher.Replace(text);
    }

    /// <summary>Gets the compiled matcher of an alias table for its current version.</summary>
    /// <param name="aliases">The alias table.</param>
    /// <returns>The matcher.</returns>
    public static MultiTermMatcher MatcherFor(AliasTable aliases)
    {
        CachedMatcher holder = Cache.GetValue(aliases, static _ => new CachedMatcher());
        lock (holder)
        {
            int version = aliases.Version;
            if (holder.Matcher is null || holder.Version != version)
            {
                // Snapshot and version are read separately: if the table changes in between, the next call rebuilds.
                holder.Matcher = MultiTermMatcher.Build(aliases.Snapshot());
                holder.Version = version;
            }

            return holder.Matcher;
        }
    }

    private sealed class CachedMatcher
    {
        public int Version { get; set; } = -1;

        public MultiTermMatcher? Matcher { get; set; }
    }

    private sealed record CachedList(IReadOnlyList<KeyValuePair<string, string>> Values, MultiTermMatcher Matcher);
}
