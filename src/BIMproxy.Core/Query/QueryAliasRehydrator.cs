// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Query;

/// <summary>
/// Replaces the aliases the AI writes in <c>query_elements</c> text criteria (family and type names, text filter values)
/// with the real values of the project, so that <c>contains "PROJECT_1"</c> finds the real project name. Only the
/// criteria change: results still leave through the egress filter, so the AI never receives the real value.
/// </summary>
public static class QueryAliasRehydrator
{
    /// <summary>Rehydrates the text criteria of a request (same rules as write requests: escape support, no-op in Open).</summary>
    /// <param name="request">Request written by the AI.</param>
    /// <param name="level">Active privacy level.</param>
    /// <param name="table">Alias table of the request's project.</param>
    /// <returns>The request with real values in its text criteria (the same instance when nothing changed).</returns>
    /// <exception cref="BimproxyException"><c>unknown_alias</c> when a criterion uses an alias BIMproxy never issued;
    /// <c>invalid_arguments</c> in Strict when a substring filter would probe masked free text.</exception>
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
    /// In Strict, free text values are masked in results; a <c>contains</c> or <c>startsWith</c> filter on them would let
    /// the AI recover the hidden text one character at a time (query oracle). Those operators only apply to string
    /// parameters, so they are refused. Residual risk (documented in ADR 0016): <c>eq</c>/<c>ne</c> and the Protected level.
    /// </summary>
    /// <param name="request">Request written by the AI.</param>
    /// <param name="level">Active privacy level.</param>
    /// <exception cref="BimproxyException"><c>invalid_arguments</c> when the level is Strict and such a filter is present.</exception>
    public static void EnsureNoMaskedTextOracle(QueryElementsRequest request, PrivacyLevel level)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (level != PrivacyLevel.Strict || request.ParameterFilters is null)
        {
            return;
        }

        foreach (ParameterFilterSpec filter in request.ParameterFilters)
        {
            if (string.Equals(filter.Op, QueryOperators.Contains, StringComparison.OrdinalIgnoreCase)
                || string.Equals(filter.Op, QueryOperators.StartsWith, StringComparison.OrdinalIgnoreCase)
                || string.Equals(filter.Op, "endsWith", StringComparison.OrdinalIgnoreCase))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Substring filters ('contains', 'startsWith') on text parameters are refused at the Strict privacy level, because free text is masked.",
                    "Use 'eq' with a full value, filter on other criteria (category, type, level), or ask the user to lower the privacy level in the BIMproxy settings.");
            }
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
