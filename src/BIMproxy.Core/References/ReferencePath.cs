// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.References;

/// <summary>Kind of one segment of a <c>$&lt;step&gt;.&lt;path&gt;</c> reference path.</summary>
internal enum ReferenceSegmentKind
{
    /// <summary>A property name: <c>.name</c>.</summary>
    Property,

    /// <summary>An array index: <c>[3]</c>.</summary>
    Index,

    /// <summary>Every item of an array: <c>[*]</c> (read chains only).</summary>
    Wildcard,
}

/// <summary>One segment of a reference path.</summary>
internal readonly struct ReferenceSegment
{
    private ReferenceSegment(ReferenceSegmentKind kind, string? propertyName, int index)
    {
        Kind = kind;
        PropertyName = propertyName;
        Index = index;
    }

    /// <summary>Gets the kind of the segment.</summary>
    public ReferenceSegmentKind Kind { get; }

    /// <summary>Gets the property name of a <see cref="ReferenceSegmentKind.Property"/> segment.</summary>
    public string? PropertyName { get; }

    /// <summary>Gets the index of a <see cref="ReferenceSegmentKind.Index"/> segment.</summary>
    public int Index { get; }

    /// <summary>Creates a property segment.</summary>
    public static ReferenceSegment ForProperty(string name) => new(ReferenceSegmentKind.Property, name, -1);

    /// <summary>Creates an array index segment.</summary>
    /// <param name="index">Non-negative index</param>
    /// <returns>The segment</returns>
    public static ReferenceSegment ForIndex(int index) => new(ReferenceSegmentKind.Index, null, index);

    /// <summary>Creates a wildcard segment.</summary>
    public static ReferenceSegment ForWildcard() => new(ReferenceSegmentKind.Wildcard, null, -1);
}

/// <summary>Caller-specific wording of reference errors.</summary>
internal sealed record ReferenceErrors(
    Func<string, string, string, BimproxyException> Invalid,
    string Syntax,
    string IndexSyntax,
    string IndexValue,
    string ArrayShape,
    string PropertyShape,
    string MissingProperty);

/// <summary>Parses and evaluates the path part of a <c>$&lt;step&gt;.&lt;path&gt;</c> reference against a JSON result.</summary>
internal static class ReferencePath
{
    private const string NoResultHint = "Reference only earlier steps that have already produced a result.";

    private const string IndexRangeHint = "Check how many items the earlier step creates or returns before indexing them.";

    /// <summary>Parses a path such as <c>.created[0].id</c> or <c>.data.items[*].element.id</c>.</summary>
    public static List<ReferenceSegment> Parse(string rawReference, string rawPath, bool allowWildcard, ReferenceErrors errors)
    {
        var segments = new List<ReferenceSegment>();
        int pos = 0;
        while (pos < rawPath.Length)
        {
            char c = rawPath[pos];
            if (c == '.')
            {
                pos++;
                int start = pos;
                while (pos < rawPath.Length && rawPath[pos] != '.' && rawPath[pos] != '[')
                {
                    pos++;
                }

                string name = rawPath.Substring(start, pos - start);
                if (name.Length == 0)
                {
                    throw errors.Invalid(
                        string.Format(CultureInfo.InvariantCulture, "Empty property name in reference '{0}'.", rawReference),
                        errors.Syntax,
                        rawReference);
                }

                segments.Add(ReferenceSegment.ForProperty(name));
            }
            else if (c == '[')
            {
                int close = rawPath.IndexOf(']', pos + 1);
                if (close < 0)
                {
                    throw errors.Invalid(
                        string.Format(CultureInfo.InvariantCulture, "Unclosed array index in reference '{0}'.", rawReference),
                        errors.IndexSyntax,
                        rawReference);
                }

                string indexText = rawPath.Substring(pos + 1, close - pos - 1);
                if (allowWildcard && string.Equals(indexText, "*", StringComparison.Ordinal))
                {
                    segments.Add(ReferenceSegment.ForWildcard());
                }
                else if (int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                {
                    segments.Add(ReferenceSegment.ForIndex(index));
                }
                else
                {
                    throw errors.Invalid(
                        string.Format(CultureInfo.InvariantCulture, "Invalid array index '{0}' in reference '{1}'.", indexText, rawReference),
                        errors.IndexValue,
                        rawReference);
                }

                pos = close + 1;
            }
            else
            {
                throw errors.Invalid(
                    string.Format(CultureInfo.InvariantCulture, "Unexpected character in reference '{0}'.", rawReference),
                    errors.Syntax,
                    rawReference);
            }
        }

        return segments;
    }

    /// <summary>Returns the step result a reference targets, or throws when that step has no result.</summary>
    public static JsonElement StepRoot(string rawReference, int targetStep, IReadOnlyList<JsonElement> stepResults, ReferenceErrors errors)
    {
        int zeroBasedStep = targetStep - 1;
        if (zeroBasedStep < 0 || zeroBasedStep >= stepResults.Count)
        {
            throw errors.Invalid(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Reference '{0}' could not be resolved because step {1} has no available result.",
                    rawReference,
                    targetStep),
                NoResultHint,
                rawReference);
        }

        return stepResults[zeroBasedStep];
    }

    /// <summary>Evaluates a path without wildcard to exactly one JSON value; any missing segment is an error.</summary>
    public static JsonElement EvaluateSingle(
        string rawReference,
        int targetStep,
        IReadOnlyList<ReferenceSegment> segments,
        JsonElement root,
        ReferenceErrors errors)
    {
        JsonElement current = root;
        foreach (ReferenceSegment segment in segments)
        {
            current = Step(rawReference, targetStep, segment, current, errors);
        }

        return current;
    }

    /// <summary>Evaluates a path that may hold <c>[*]</c> segments to the list of every value it reaches, in document order.</summary>
    public static List<JsonElement> EvaluateAll(
        string rawReference,
        int targetStep,
        IReadOnlyList<ReferenceSegment> segments,
        JsonElement root,
        int maxItems,
        ReferenceErrors errors)
    {
        var results = new List<JsonElement>();
        Func<BimproxyException>? error = Collect(rawReference, targetStep, segments, 0, root, maxItems, errors, results);
        return error is null ? results : throw error();
    }

    /// <summary>Whether the segments hold at least one <c>[*]</c>.</summary>
    public static bool HasWildcard(IReadOnlyList<ReferenceSegment> segments)
    {
        foreach (ReferenceSegment segment in segments)
        {
            if (segment.Kind == ReferenceSegmentKind.Wildcard)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes the segments in the path syntax of <c>ModelField</c> (<c>data.items[].name</c>): indices and wildcards
    /// become <c>[]</c>.
    /// </summary>
    public static string ToModelFieldPath(IReadOnlyList<ReferenceSegment> segments)
    {
        var builder = new StringBuilder();
        foreach (ReferenceSegment segment in segments)
        {
            if (segment.Kind == ReferenceSegmentKind.Property)
            {
                if (builder.Length > 0)
                {
                    builder.Append('.');
                }

                builder.Append(segment.PropertyName);
            }
            else
            {
                builder.Append("[]");
            }
        }

        return builder.ToString();
    }

    // Walks the path from 'position'. Returns null when it ended (value added, or null below a wildcard skipped),
    // else an error factory, so wildcard items are skipped without exceptions.
    private static Func<BimproxyException>? Collect(
        string rawReference,
        int targetStep,
        IReadOnlyList<ReferenceSegment> segments,
        int position,
        JsonElement current,
        int maxItems,
        ReferenceErrors errors,
        List<JsonElement> results)
    {
        for (int i = position; i < segments.Count; i++)
        {
            ReferenceSegment segment = segments[i];
            if (segment.Kind != ReferenceSegmentKind.Wildcard)
            {
                if (!TryStep(segment, current, out JsonElement next))
                {
                    JsonElement failedAt = current;
                    return () => StepError(rawReference, targetStep, segment, failedAt, errors);
                }

                current = next;
                continue;
            }

            if (current.ValueKind != JsonValueKind.Array)
            {
                JsonValueKind kind = current.ValueKind;
                return () => errors.Invalid(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Reference '{0}' failed: cannot apply [*] to a JSON {1}.",
                        rawReference,
                        kind),
                    errors.ArrayShape,
                    rawReference);
            }

            Func<BimproxyException>? firstError = null;
            bool reachedAny = false;
            int itemCount = 0;
            foreach (JsonElement item in current.EnumerateArray())
            {
                itemCount++;
                int before = results.Count;
                Func<BimproxyException>? error = Collect(rawReference, targetStep, segments, i + 1, item, maxItems, errors, results);
                firstError ??= error;
                reachedAny |= results.Count > before;
            }

            return itemCount > 0 && !reachedAny ? firstError : null;
        }

        if (current.ValueKind == JsonValueKind.Null && HasWildcard(segments))
        {
            return null;
        }

        if (results.Count >= maxItems)
        {
            throw new BimproxyException(
                ErrorCodes.LimitExceeded,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Reference '{0}' reaches more than {1} values.",
                    rawReference,
                    maxItems),
                "Narrow the earlier step (filters, category, level) so that each step handles at most this many items.",
                ErrorDetails.Technical(("reference", rawReference)));
        }

        results.Add(current);
        return null;
    }

    private static JsonElement Step(string rawReference, int targetStep, ReferenceSegment segment, JsonElement current, ReferenceErrors errors) =>
        TryStep(segment, current, out JsonElement next)
            ? next
            : throw StepError(rawReference, targetStep, segment, current, errors);

    private static bool TryStep(ReferenceSegment segment, JsonElement current, out JsonElement next)
    {
        next = default;
        if (segment.Kind == ReferenceSegmentKind.Index)
        {
            if (current.ValueKind != JsonValueKind.Array || segment.Index < 0 || segment.Index >= current.GetArrayLength())
            {
                return false;
            }

            next = current[segment.Index];
            return true;
        }

        return current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment.PropertyName!, out next);
    }

    private static BimproxyException StepError(string rawReference, int targetStep, ReferenceSegment segment, JsonElement current, ReferenceErrors errors)
    {
        if (segment.Kind == ReferenceSegmentKind.Index)
        {
            if (current.ValueKind != JsonValueKind.Array)
            {
                return errors.Invalid(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Reference '{0}' failed: cannot apply array index [{1}] to a JSON {2}.",
                        rawReference,
                        segment.Index,
                        current.ValueKind),
                    errors.ArrayShape,
                    rawReference);
            }

            return errors.Invalid(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Reference '{0}' failed: array index [{1}] is out of range (length {2}).",
                    rawReference,
                    segment.Index,
                    current.GetArrayLength()),
                IndexRangeHint,
                rawReference);
        }

        if (current.ValueKind != JsonValueKind.Object)
        {
            return errors.Invalid(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Reference '{0}' failed: cannot access property '{1}' on a JSON {2}.",
                    rawReference,
                    segment.PropertyName,
                    current.ValueKind),
                errors.PropertyShape,
                rawReference);
        }

        return errors.Invalid(
            string.Format(
                CultureInfo.InvariantCulture,
                "Reference '{0}' failed: property '{1}' does not exist on step {2} result.",
                rawReference,
                segment.PropertyName,
                targetStep),
            errors.MissingProperty,
            rawReference);
    }
}
