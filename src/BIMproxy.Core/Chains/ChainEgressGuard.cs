// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Chains;

/// <summary>
/// Defence in depth of the derived-result entry (ADR 0030 §3). The evaluator only copies values of the anonymized inner
/// responses; this guard checks it while the response is written: every string must be a string of an inner response
/// and every property name a name of an inner response, of the return clause or of the evaluator. Anything else is
/// masked (fail-closed). At the Strict level a free-text field that is not a mask is masked too.
/// </summary>
internal sealed class ChainEgressGuard
{
    // Property names the evaluator writes itself (ChainReturnEvaluator).
    private static readonly string[] EvaluatorNames =
        ["rows", "total", "returned", "truncated", "incomparable", "groups", "key", "count", "sum", "min", "max", "skippedValues"];

    private static readonly char[] PathSeparators = ['.', '[', ']'];

    private readonly HashSet<string> _strings = new(StringComparer.Ordinal);
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly bool _strict;
    private readonly Func<string, DataClass, string> _mask;
    private readonly Func<string, string> _scrub;

    /// <summary>Initializes the guard.</summary>
    /// <param name="sources">Anonymized envelopes of the inner calls.</param>
    /// <param name="returnClause">Return clause of the request.</param>
    /// <param name="strict">Whether the inner responses were rendered at the Strict level.</param>
    /// <param name="mask">Renders the mask of a value of a class.</param>
    /// <param name="scrub">Replaces the sensitive values known to the server's own filter (a second barrier; none in practice).</param>
    public ChainEgressGuard(IReadOnlyList<JsonElement> sources, JsonElement returnClause, bool strict, Func<string, DataClass, string> mask, Func<string, string> scrub)
    {
        _strict = strict;
        _mask = mask;
        _scrub = scrub;
        foreach (JsonElement source in sources)
        {
            Collect(source, _strings, _names, depth: 0);
        }

        foreach (string name in EvaluatorNames)
        {
            _ = _names.Add(name);
        }

        // Names written by the AI in the clause (aliases of joins, segments of select and groupBy paths).
        var requestStrings = new HashSet<string>(StringComparer.Ordinal);
        Collect(returnClause, requestStrings, _names, depth: 0);
        foreach (string text in requestStrings)
        {
            _ = _names.Add(text);
            foreach (string segment in text.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                _ = _names.Add(segment);
            }
        }
    }

    /// <summary>Gets the number of strings and names masked by the guard (zero when the evaluator behaved).</summary>
    public int Masked { get; private set; }

    /// <summary>Writes a value, checking every string and property name.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="value">The value.</param>
    /// <param name="tokens">Path of the value (property names and <c>[]</c>), from the envelope root.</param>
    /// <param name="classes">Model fields of the response, or null when the value carries none.</param>
    public void Write(Utf8JsonWriter writer, JsonElement value, List<string> tokens, ChainFieldClasses? classes)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    writer.WritePropertyName(_names.Contains(property.Name) ? property.Name : MaskOf(property.Name, DataClass.FreeText));
                    tokens.Add(property.Name);
                    Write(writer, property.Value, tokens, classes);
                    tokens.RemoveAt(tokens.Count - 1);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                tokens.Add("[]");
                foreach (JsonElement item in value.EnumerateArray())
                {
                    Write(writer, item, tokens, classes);
                }

                tokens.RemoveAt(tokens.Count - 1);
                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                writer.WriteStringValue(CheckString(value.GetString() ?? string.Empty, classes?.ClassOf(tokens)));
                break;

            default:
                value.WriteTo(writer);
                break;
        }
    }

    /// <summary>Checks one string that is not inside a JSON value (the model version).</summary>
    /// <param name="text">The string.</param>
    /// <param name="dataClass">Data class of the field, or null when it is not model text.</param>
    /// <returns>The string, or its mask.</returns>
    public string CheckString(string text, DataClass? dataClass = null)
    {
        if (!_strings.Contains(text))
        {
            return MaskOf(text, dataClass ?? DataClass.FreeText);
        }

        if (_strict && dataClass == DataClass.FreeText && text.Length > 0 && !ChainValues.IsMasked(text))
        {
            return MaskOf(text, DataClass.FreeText);
        }

        return _scrub(text);
    }

    private string MaskOf(string text, DataClass dataClass)
    {
        Masked++;
        return _mask(text, dataClass);
    }

    private static void Collect(JsonElement value, HashSet<string> strings, HashSet<string> names, int depth)
    {
        if (depth > 64)
        {
            return;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    _ = names.Add(property.Name);
                    Collect(property.Value, strings, names, depth + 1);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in value.EnumerateArray())
                {
                    Collect(item, strings, names, depth + 1);
                }

                break;

            case JsonValueKind.String:
                _ = strings.Add(value.GetString() ?? string.Empty);
                break;

            default:
                break;
        }
    }
}
