// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Correspondence between sensitive values and their typed aliases (<c>PERSON_3</c>), stable for a project.
/// Thread-safe. It is kept in memory.
/// Every known sensitive value is propagated: it is replaced wherever it appears in any outgoing text.
/// </summary>
public sealed class AliasTable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _aliasByNormalizedValue = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _valueByAlias = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);
    private int _version;

    /// <summary>Gets a number incremented whenever a value is added (cache key of compiled searches).</summary>
    public int Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>Returns the alias of a sensitive value, creating it if needed.</summary>
    /// <param name="value">The sensitive value (raw).</param>
    /// <param name="category">Alias category (see <see cref="Aliases"/>).</param>
    /// <returns>The alias.</returns>
    public string GetOrAdd(string value, string category)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A sensitive value cannot be empty.", nameof(value));
        }

        string key = TextNormalizer.Normalize(value.Trim());
        string alias;
        lock (_gate)
        {
            if (_aliasByNormalizedValue.TryGetValue(key, out string? existing))
            {
                return existing;
            }


            _counters.TryGetValue(category, out int count);
            count++;
            _counters[category] = count;
            alias = category + "_" + count.ToString(CultureInfo.InvariantCulture);
            _aliasByNormalizedValue[key] = alias;
            _valueByAlias[alias] = value.Trim();
            _version++;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return alias;
    }

    /// <summary>Raised after a new alias was added (outside the table lock). Never carries values.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the number of aliases.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _valueByAlias.Count;
            }
        }
    }

    /// <summary>Exports the table for persistence (pairs alias → value).</summary>
    /// <returns>The entries, ordered by alias.</returns>
    public IReadOnlyList<AliasEntry> Export()
    {
        lock (_gate)
        {
            return _valueByAlias
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new AliasEntry(p.Key, p.Value))
                .ToArray();
        }
    }

    /// <summary>Rebuilds a table from exported entries; malformed or conflicting entries are skipped.</summary>
    /// <param name="entries">The entries.</param>
    /// <returns>The table.</returns>
    public static AliasTable Import(IEnumerable<AliasEntry> entries)
    {
        if (entries is null)
        {
            throw new ArgumentNullException(nameof(entries));
        }

        var table = new AliasTable();
        foreach (AliasEntry entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Value) || entry.Alias is null)
            {
                continue;
            }

            System.Text.RegularExpressions.Match match = Aliases.AliasPattern.Match(entry.Alias);
            if (!match.Success || match.Length != entry.Alias.Length)
            {
                continue;
            }

            int underscore = entry.Alias.LastIndexOf('_');
            string category = entry.Alias.Substring(0, underscore);
            int number = int.Parse(entry.Alias.Substring(underscore + 1), CultureInfo.InvariantCulture);
            string key = TextNormalizer.Normalize(entry.Value.Trim());
            if (table._aliasByNormalizedValue.ContainsKey(key) || table._valueByAlias.ContainsKey(entry.Alias))
            {
                continue;
            }

            table._aliasByNormalizedValue[key] = entry.Alias;
            table._valueByAlias[entry.Alias] = entry.Value.Trim();
            table._counters.TryGetValue(category, out int count);
            table._counters[category] = Math.Max(count, number);
        }

        table._version = table._valueByAlias.Count;
        return table;
    }

    /// <summary>Returns the known sensitive values with their alias, longest first (for propagation).</summary>
    /// <returns>A snapshot.</returns>
    public IReadOnlyList<KeyValuePair<string, string>> Snapshot()
    {
        lock (_gate)
        {
            return _valueByAlias
                .Select(p => new KeyValuePair<string, string>(p.Value, p.Key))
                .OrderByDescending(p => p.Key.Length)
                .ToArray();
        }
    }

    /// <summary>
    /// Replaces every alias in a text written by the AI with the real value ("Project PROJECT_1 - Phase 2").
    /// Used before writing to the model.
    /// </summary>
    /// <param name="text">Text written by the AI.</param>
    /// <returns>The text with real values.</returns>
    /// <exception cref="BimproxyException"><c>unknown_alias</c> when the text contains an alias BIMproxy never issued.</exception>
    public string Rehydrate(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        lock (_gate)
        {
            return Aliases.AliasPattern.Replace(text, match =>
                _valueByAlias.TryGetValue(match.Value, out string? value)
                    ? value
                    : throw new BimproxyException(
                        ErrorCodes.UnknownAlias,
                        "The text contains an alias that BIMproxy never issued.",
                        "Use only aliases returned by BIMproxy in this project; do not invent new ones."));
        }
    }

    /// <summary>Returns the real value of an alias issued by this table (local display only, never sent to the AI).</summary>
    /// <param name="alias">The alias, such as <c>PROJECT_1</c>.</param>
    /// <param name="value">The real value, when known.</param>
    /// <returns>True when the alias is known.</returns>
    public bool TryResolve(string alias, out string value)
    {
        lock (_gate)
        {
            if (alias is not null && _valueByAlias.TryGetValue(alias, out string? found))
            {
                value = found;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    internal static MatchCollection FindAliasShapedTokens(string text) => Aliases.AliasPattern.Matches(text);
}

/// <summary>A persisted alias: the alias and the real value it stands for.</summary>
/// <param name="Alias">The alias, such as <c>PROJECT_1</c>.</param>
/// <param name="Value">The real value.</param>
public sealed record AliasEntry(string Alias, string Value);
