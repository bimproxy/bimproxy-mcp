// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Naming;

/// <summary>
/// One entry in a <see cref="NameResolver{TKey}"/>: a strongly-typed internal key, its canonical string id
/// (e.g. <c>OST_Walls</c>), and its localized display labels keyed by language code (e.g. <c>current</c>, <c>en</c>, <c>fr</c>).
/// </summary>
/// <typeparam name="TKey">Internal key type.</typeparam>
/// <param name="Key">Internal key.</param>
/// <param name="Id">Canonical internal identifier string.</param>
/// <param name="Labels">Localized display labels keyed by language code.</param>
public sealed record NameEntry<TKey>(
    TKey Key,
    string Id,
    IReadOnlyDictionary<string, string> Labels)
    where TKey : notnull
{
    /// <summary>
    /// Gets the best available display label for this entry, preferring <paramref name="preferredLanguage"/>,
    /// then <c>current</c>, <c>en</c>, <c>fr</c>, any other non-empty label, and finally <see cref="Id"/>.
    /// </summary>
    /// <param name="preferredLanguage">Optional preferred language code.</param>
    /// <returns>The display label.</returns>
    public string GetDisplayLabel(string? preferredLanguage = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredLanguage)
            && Labels.TryGetValue(preferredLanguage!, out string? preferred)
            && !string.IsNullOrWhiteSpace(preferred))
        {
            return preferred;
        }

        if (Labels.TryGetValue("current", out string? current) && !string.IsNullOrWhiteSpace(current))
        {
            return current;
        }

        if (Labels.TryGetValue("en", out string? english) && !string.IsNullOrWhiteSpace(english))
        {
            return english;
        }

        if (Labels.TryGetValue("fr", out string? french) && !string.IsNullOrWhiteSpace(french))
        {
            return french;
        }

        foreach (KeyValuePair<string, string> pair in Labels.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value;
            }
        }

        return Id;
    }
}

/// <summary>Outcome of <see cref="NameResolver{TKey}.Resolve"/>: resolved, ambiguous, or not found.</summary>
/// <typeparam name="TKey">Internal key type.</typeparam>
public abstract record NameResolution<TKey>
    where TKey : notnull
{
    private protected NameResolution()
    {
    }
}

/// <summary>The input matched a single entry.</summary>
/// <typeparam name="TKey">Internal key type.</typeparam>
/// <param name="Entry">The resolved entry.</param>
public sealed record ResolvedName<TKey>(NameEntry<TKey> Entry) : NameResolution<TKey>
    where TKey : notnull;

/// <summary>The input matched more than one entry; the caller must disambiguate using one of the internal ids.</summary>
/// <typeparam name="TKey">Internal key type.</typeparam>
/// <param name="Candidates">Matching entries, ordered by internal id.</param>
public sealed record AmbiguousName<TKey>(IReadOnlyList<NameEntry<TKey>> Candidates) : NameResolution<TKey>
    where TKey : notnull;

/// <summary>The input did not match any entry; closest suggestions are ranked by edit distance.</summary>
/// <typeparam name="TKey">Internal key type.</typeparam>
/// <param name="Suggestions">Up to the requested maximum number of closest entries.</param>
public sealed record NameNotFound<TKey>(IReadOnlyList<NameEntry<TKey>> Suggestions) : NameResolution<TKey>
    where TKey : notnull;

/// <summary>
/// Pure language-independent resolver from user/AI text (internal id or localized label) to a stable internal key.
/// Resolution order: exact id (ordinal, then case-insensitive), then normalized label (case- and accent-insensitive),
/// then closest suggestions by edit distance.
/// </summary>
/// <typeparam name="TKey">Internal key type.</typeparam>
public sealed class NameResolver<TKey>
    where TKey : notnull
{
    /// <summary>Default maximum number of suggestions returned on <see cref="NameNotFound{TKey}"/>.</summary>
    public const int DefaultMaxSuggestions = 5;

    private readonly List<IndexedEntry> _entries;
    private readonly Dictionary<string, NameEntry<TKey>> _byExactId;
    private readonly Dictionary<string, List<NameEntry<TKey>>> _byIgnoreCaseId;
    private readonly Dictionary<string, List<NameEntry<TKey>>> _byNormalizedLabel;

    /// <summary>Initializes a new resolver from the supplied entries.</summary>
    /// <param name="entries">Entries to index. Every entry must have a non-empty, unique <see cref="NameEntry{TKey}.Id"/>.</param>
    public NameResolver(IEnumerable<NameEntry<TKey>> entries)
    {
        if (entries is null)
        {
            throw new ArgumentNullException(nameof(entries));
        }

        _entries = new List<IndexedEntry>();
        _byExactId = new Dictionary<string, NameEntry<TKey>>(StringComparer.Ordinal);
        _byIgnoreCaseId = new Dictionary<string, List<NameEntry<TKey>>>(StringComparer.OrdinalIgnoreCase);
        _byNormalizedLabel = new Dictionary<string, List<NameEntry<TKey>>>(StringComparer.Ordinal);

        List<NameEntry<TKey>> ordered = entries
            .OrderBy(e => e?.Id ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        foreach (NameEntry<TKey> entry in ordered)
        {
            if (entry is null)
            {
                throw new ArgumentException("Entries cannot contain null.", nameof(entries));
            }

            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                throw new ArgumentException("Every entry must have a non-empty internal id.", nameof(entries));
            }

            if (_byExactId.ContainsKey(entry.Id))
            {
                throw new ArgumentException($"Duplicate entry id '{entry.Id}'.", nameof(entries));
            }

            _byExactId.Add(entry.Id, entry);
            AddToBucket(_byIgnoreCaseId, entry.Id, entry);

            var normalizedLabels = new List<string>();
            var seenLabelsForEntry = new HashSet<string>(StringComparer.Ordinal);
            if (entry.Labels is not null)
            {
                foreach (string rawLabel in entry.Labels.Values)
                {
                    string normalized = NameNormalizer.Normalize(rawLabel);
                    if (normalized.Length == 0 || !seenLabelsForEntry.Add(normalized))
                    {
                        continue;
                    }

                    normalizedLabels.Add(normalized);
                    AddToBucket(_byNormalizedLabel, normalized, entry);
                }
            }

            _entries.Add(new IndexedEntry(entry, NameNormalizer.Normalize(entry.Id), normalizedLabels));
        }
    }

    /// <summary>Gets the number of indexed entries.</summary>
    public int Count => _entries.Count;

    /// <summary>Resolves an internal id or localized label.</summary>
    /// <param name="input">Raw input from the AI or caller.</param>
    /// <param name="maxSuggestions">Maximum number of closest suggestions when not found (default 5).</param>
    /// <returns>A <see cref="ResolvedName{TKey}"/>, <see cref="AmbiguousName{TKey}"/>, or <see cref="NameNotFound{TKey}"/>.</returns>
    public NameResolution<TKey> Resolve(string? input, int maxSuggestions = DefaultMaxSuggestions)
    {
        if (maxSuggestions < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSuggestions), "maxSuggestions cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            return new NameNotFound<TKey>(Array.Empty<NameEntry<TKey>>());
        }

        string trimmed = input!.Trim();

        // 1. Exact id match (ordinal, then case-insensitive).
        if (_byExactId.TryGetValue(trimmed, out NameEntry<TKey>? exact))
        {
            return new ResolvedName<TKey>(exact);
        }

        if (_byIgnoreCaseId.TryGetValue(trimmed, out List<NameEntry<TKey>>? idMatches))
        {
            return idMatches.Count == 1
                ? new ResolvedName<TKey>(idMatches[0])
                : new AmbiguousName<TKey>(idMatches.ToArray());
        }

        // 2. Normalized label match (case- and accent-insensitive across all indexed languages).
        string normalized = NameNormalizer.Normalize(trimmed);
        if (normalized.Length == 0)
        {
            return new NameNotFound<TKey>(Array.Empty<NameEntry<TKey>>());
        }

        if (_byNormalizedLabel.TryGetValue(normalized, out List<NameEntry<TKey>>? labelMatches))
        {
            return labelMatches.Count == 1
                ? new ResolvedName<TKey>(labelMatches[0])
                : new AmbiguousName<TKey>(labelMatches.ToArray());
        }

        // 3. Not found: rank closest entries by edit distance against normalized id and labels.
        if (maxSuggestions == 0 || _entries.Count == 0)
        {
            return new NameNotFound<TKey>(Array.Empty<NameEntry<TKey>>());
        }

        NameEntry<TKey>[] suggestions = _entries
            .Select(indexed => (indexed.Entry, Distance: BestDistance(normalized, indexed)))
            .OrderBy(item => item.Distance)
            .ThenBy(item => item.Entry.Id, StringComparer.Ordinal)
            .Take(maxSuggestions)
            .Select(item => item.Entry)
            .ToArray();

        return new NameNotFound<TKey>(suggestions);
    }

    private static int BestDistance(string normalizedQuery, IndexedEntry indexed)
    {
        int best = NameNormalizer.EditDistance(normalizedQuery, indexed.NormalizedId);
        foreach (string label in indexed.NormalizedLabels)
        {
            int distance = NameNormalizer.EditDistance(normalizedQuery, label);
            if (distance < best)
            {
                best = distance;
            }
        }

        return best;
    }

    private static void AddToBucket(Dictionary<string, List<NameEntry<TKey>>> map, string key, NameEntry<TKey> entry)
    {
        if (!map.TryGetValue(key, out List<NameEntry<TKey>>? bucket))
        {
            bucket = new List<NameEntry<TKey>>(1);
            map.Add(key, bucket);
        }

        bucket.Add(entry);
    }

    private sealed class IndexedEntry
    {
        public IndexedEntry(NameEntry<TKey> entry, string normalizedId, IReadOnlyList<string> normalizedLabels)
        {
            Entry = entry;
            NormalizedId = normalizedId;
            NormalizedLabels = normalizedLabels;
        }

        public NameEntry<TKey> Entry { get; }

        public string NormalizedId { get; }

        public IReadOnlyList<string> NormalizedLabels { get; }
    }
}

/// <summary>Converts <see cref="NameResolution{TKey}"/> failures into structured <see cref="BimproxyException"/> errors.</summary>
public static class NameResolutionErrors
{
    /// <summary>
    /// Returns the resolved entry or throws a structured <see cref="BimproxyException"/>:
    /// <see cref="ErrorCodes.InvalidArguments"/> with suggestions on <see cref="NameNotFound{TKey}"/>,
    /// <see cref="ErrorCodes.AmbiguousName"/> with candidates on <see cref="AmbiguousName{TKey}"/>.
    /// </summary>
    /// <typeparam name="TKey">Internal key type.</typeparam>
    /// <param name="resolution">Resolution outcome.</param>
    /// <param name="input">Original input string supplied by the caller.</param>
    /// <param name="entityKind">Static BIMproxy noun describing the target (e.g. <c>"category"</c> or <c>"parameter"</c>).</param>
    /// <param name="preferredLanguage">Preferred language for display labels in error details.</param>
    /// <param name="discoveryHint">Optional custom hint for not-found errors.</param>
    /// <returns>The resolved entry.</returns>
    public static NameEntry<TKey> UnwrapOrThrow<TKey>(
        NameResolution<TKey> resolution,
        string input,
        string entityKind,
        string? preferredLanguage = null,
        string? discoveryHint = null)
        where TKey : notnull
    {
        if (resolution is null)
        {
            throw new ArgumentNullException(nameof(resolution));
        }

        if (string.IsNullOrWhiteSpace(entityKind))
        {
            throw new ArgumentException("entityKind is required.", nameof(entityKind));
        }

        switch (resolution)
        {
            case ResolvedName<TKey> resolved:
                return resolved.Entry;

            case AmbiguousName<TKey> ambiguous:
                {
                    IReadOnlyDictionary<string, ModelText> details = ErrorDetails.Technical(
                        ("input", input),
                        ("candidates", FormatEntries(ambiguous.Candidates, preferredLanguage)));
                    throw new BimproxyException(
                        ErrorCodes.AmbiguousName,
                        $"Ambiguous {entityKind} name: it matches more than one internal identifier.",
                        "Retry using one of the exact internal ids listed in 'details.candidates'.",
                        details);
                }

            case NameNotFound<TKey> notFound:
                {
                    var pairs = new List<(string Key, string Value)> { ("input", input) };
                    if (notFound.Suggestions.Count > 0)
                    {
                        pairs.Add(("suggestions", FormatEntries(notFound.Suggestions, preferredLanguage)));
                    }

                    IReadOnlyDictionary<string, ModelText> details = ErrorDetails.Technical(pairs.ToArray());
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        $"Unknown {entityKind} name or identifier.",
                        discoveryHint ?? "Retry using one of the exact internal ids listed in 'details.suggestions'.",
                        details);
                }

            default:
                throw new InvalidOperationException("Unsupported resolution outcome.");
        }
    }

    private static string FormatEntries<TKey>(IReadOnlyList<NameEntry<TKey>> entries, string? preferredLanguage)
        where TKey : notnull
    {
        return string.Join(", ", entries.Select(entry => FormatEntry(entry, preferredLanguage)));
    }

    private static string FormatEntry<TKey>(NameEntry<TKey> entry, string? preferredLanguage)
        where TKey : notnull
    {
        string label = entry.GetDisplayLabel(preferredLanguage);
        return string.Equals(label, entry.Id, StringComparison.Ordinal)
            ? entry.Id
            : $"{entry.Id} ({label})";
    }
}
