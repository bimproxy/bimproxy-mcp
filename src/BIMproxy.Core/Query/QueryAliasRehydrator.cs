// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Query;

/// <summary>
/// Replaces the aliases the AI writes in <c>query_elements</c> text criteria (family and type names, text filter
/// values) with the real values of the project, so that <c>contains "PROJECT_1"</c> finds the real project name.
/// </summary>
public static class QueryAliasRehydrator
{
    /// <summary>Rehydrates the text criteria of a request (same rules as write requests: escape support, no-op in Open).</summary>
    public static QueryElementsRequest Rehydrate(QueryElementsRequest request, PrivacyLevel level, AliasTable table)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (table is null)
        {
            throw new ArgumentNullException(nameof(table));
        }

        EnsureNoMaskedTextOracle(request, level);

        bool changed = false;
        string? family = Text(request.FamilyName, level, table, ref changed);
        string? type = Text(request.TypeName, level, table, ref changed);
        bool filtersChanged = false;
        ParameterFilterSpec[]? filters = request.ParameterFilters?.Select(filter =>
        {
            if (filter.Value is not { ValueKind: JsonValueKind.String } value)
            {
                return filter;
            }

            string original = value.GetString() ?? string.Empty;
            bool textChanged = false;
            string real = Text(original, level, table, ref textChanged)!;
            if (!textChanged)
            {
                return filter;
            }

            filtersChanged = true;
            return filter with { Value = StringElement(real) };
        }).ToArray();

        changed |= filtersChanged;
        return changed
            ? request with { FamilyName = family, TypeName = type, ParameterFilters = filters }
            : request;
    }

    /// <summary>
    /// In Strict, free text values are masked in results; a part (<c>contains</c>, <c>startsWith</c>) or order
    /// (<c>lt</c>, <c>gt</c>... with a text value) filter on them would let the AI recover the hidden text one character
    /// at a time (<see cref="TextOracleGuard"/>). Numeric comparisons stay allowed. Protected is checked by the executor,
    /// which knows the parameter.
    /// </summary>
    public static void EnsureNoMaskedTextOracle(QueryElementsRequest request, PrivacyLevel level)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.ParameterFilters is null)
        {
            return;
        }

        foreach (ParameterFilterSpec filter in request.ParameterFilters)
        {
            TextComparison comparison = TextOracleGuard.Classify(filter.Op);

            // A number compared by order is not text.
            if (comparison == TextComparison.Ordering && filter.Value is not { ValueKind: JsonValueKind.String })
            {
                continue;
            }

            TextOracleGuard.Ensure(comparison, level, valuesAliased: false);
        }
    }

    private static JsonElement StringElement(string value)
    {
        using JsonDocument document = JsonDocument.Parse("\"" + JsonEncodedText.Encode(value).ToString() + "\"");
        return document.RootElement.Clone();
    }

    private static string? Text(string? text, PrivacyLevel level, AliasTable table, ref bool changed)
    {
        if (text is null)
        {
            return text;
        }

        string real = AliasRehydrator.RehydrateText(text, level, table);
        if (!string.Equals(real, text, StringComparison.Ordinal))
        {
            changed = true;
        }

        return real;
    }
}
