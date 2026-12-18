// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.References;

namespace BIMproxy.Core.Chains;

/// <summary>Validates a <c>return</c> clause and resolves its sources, fields, joins, conditions and tolerances.</summary>
internal static class ChainReturnPlanner
{
    private const decimal MaxTolerance = 1_000_000_000m;

    private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FieldPathPattern = new(
        @"^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\d+\])*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PropertyPathPattern = new(
        @"^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly ReferenceErrors ReturnReferenceErrors = new(
        (reason, hint, _) => ChainReturnSpec.Invalid("return", reason, hint),
        Syntax: "Use '$<step>.<path>' such as '$1.data.items' or '$1.data.items[*]'.",
        IndexSyntax: "Use '[n]' or '[*]' array segments.",
        IndexValue: "Use a non-negative integer array index such as '[0]', or '[*]' for every item.",
        ArrayShape: "'[n]' and '[*]' apply to arrays only; describe_tool gives the response shape.",
        PropertyShape: "Check the path into the step's response envelope (for example '$1.data.items').",
        MissingProperty: "Use fields of the step's response envelope: data.<toolField>.");

    private enum FieldUse
    {
        Compared,
        Grouped,
        Aggregated,
        Selected,
    }

    /// <summary>Builds the plan of a <c>return</c> clause, or throws the validation error of its first invalid member.</summary>
    public static ChainReturnPlan Build(ChainReturnSpec spec, IReadOnlyList<ChainStepResult> steps, PrivacyLevel privacy)
    {
        ChainReturnSource baseSource = ResolveSource(spec.From, "return.from", steps);
        var sources = new List<ChainReturnSource> { baseSource };
        var aliases = new List<string>();
        var joins = new List<ChainJoinPlan>();
        for (int j = 0; j < spec.Joins.Count; j++)
        {
            ChainJoin join = spec.Joins[j] ?? throw ChainReturnSpec.Invalid(Indexed("return.join", j), "a join must not be null.", "Remove the null entry.");
            string path = Indexed("return.join", j);
            if (join.As is null || !Identifier.IsMatch(join.As) || aliases.Contains(join.As, StringComparer.Ordinal))
            {
                throw ChainReturnSpec.Invalid(path + ".as", "'as' must be a new identifier.", "Name each join once, for example 'host' or 'sheet'.");
            }

            ChainReturnSource source = ResolveSource(join.From, path + ".from", steps);
            ChainReturnField on = ResolveField(join.On, path + ".on", sources, aliases, FieldUse.Compared);
            ChainReturnField equals = ResolveField(join.EqualsField, path + ".equals", [source], [], FieldUse.Compared);
            RefuseFreeTextAtStrict(privacy, path + ".on", on);
            RefuseFreeTextAtStrict(privacy, path + ".equals", equals);
            joins.Add(new ChainJoinPlan(source, on, equals, join.Kind, join.As));
            sources.Add(source);
            aliases.Add(join.As);
        }

        var conditions = new List<ChainConditionPlan>();
        for (int i = 0; i < spec.Where.Count; i++)
        {
            string path = Indexed("return.where", i);
            ChainCondition condition = spec.Where[i] ?? throw ChainReturnSpec.Invalid(path, "a condition must not be null.", "Remove the null entry.");
            conditions.Add(PlanCondition(condition, path, sources, aliases, privacy));
        }

        bool hasAggregates = spec.Count || spec.Sum.Count > 0 || spec.Min.Count > 0 || spec.Max.Count > 0;
        if (spec.Select.Count > 0 && (spec.GroupBy.Count > 0 || hasAggregates))
        {
            throw ChainReturnSpec.Invalid(
                "return.select",
                "'select' applies to rows; it cannot be combined with groupBy, count, sum, min or max.",
                "Group keys come from 'groupBy'; drop 'select', or drop the grouping and aggregates.");
        }

        if (spec.Limit is { } limit && (limit < 1 || limit > BimproxyLimits.MaxChainItemsPerStep))
        {
            throw ChainReturnSpec.Invalid(
                "return.limit",
                string.Format(CultureInfo.InvariantCulture, "'limit' must be 1 to {0}.", BimproxyLimits.MaxChainItemsPerStep),
                "Leave 'limit' out to return every row or group.");
        }

        List<ChainReturnField> groupBy = OutputFields(spec.GroupBy, "return.groupBy", sources, aliases, FieldUse.Grouped);
        for (int i = 0; i < groupBy.Count; i++)
        {
            RefuseFreeTextAtStrict(privacy, Indexed("return.groupBy", i), groupBy[i]);
        }

        return new ChainReturnPlan(
            baseSource,
            joins,
            conditions,
            groupBy,
            spec.Count,
            OutputFields(spec.Sum, "return.sum", sources, aliases, FieldUse.Aggregated),
            OutputFields(spec.Min, "return.min", sources, aliases, FieldUse.Aggregated),
            OutputFields(spec.Max, "return.max", sources, aliases, FieldUse.Aggregated),
            OutputFields(spec.Select, "return.select", sources, aliases, FieldUse.Selected),
            spec.Limit,
            hasAggregates);
    }

    private static ChainConditionPlan PlanCondition(
        ChainCondition condition,
        string path,
        List<ChainReturnSource> sources,
        List<string> aliases,
        PrivacyLevel privacy)
    {
        bool presence = condition.Op is ChainComparison.Exists or ChainComparison.Missing;
        bool ordering = condition.Op is ChainComparison.Lt or ChainComparison.Le or ChainComparison.Gt or ChainComparison.Ge;
        if (!Enum.IsDefined(typeof(ChainComparison), condition.Op))
        {
            throw ChainReturnSpec.Invalid(path + ".op", "unknown operator.", "Use eq, ne, lt, le, gt, ge, exists or missing.");
        }

        ChainReturnField field = ResolveField(condition.Field, path + ".field", sources, aliases, FieldUse.Compared);
        bool hasValue = condition.Value is { ValueKind: not JsonValueKind.Undefined };
        bool hasOther = condition.OtherField is not null;
        if (presence)
        {
            if (hasValue || hasOther || condition.Tolerance is not null)
            {
                throw ChainReturnSpec.Invalid(path, "'exists' and 'missing' take no value, otherField or tolerance.", "Remove them, or use a comparison operator.");
            }

            return new ChainConditionPlan(field, condition.Op, null, null, null);
        }

        if (hasValue == hasOther)
        {
            throw ChainReturnSpec.Invalid(path, "give exactly one of 'value' and 'otherField'.", "Compare the field with a constant ('value') or with another field ('otherField').");
        }

        RefuseFreeTextAtStrict(privacy, path + ".field", field);
        ChainReturnField? other = null;
        if (hasOther)
        {
            other = ResolveField(condition.OtherField!, path + ".otherField", sources, aliases, FieldUse.Compared);
            RefuseFreeTextAtStrict(privacy, path + ".otherField", other);
        }
        else
        {
            JsonValueKind kind = condition.Value!.Value.ValueKind;
            bool scalar = kind is JsonValueKind.Number or JsonValueKind.String or JsonValueKind.True or JsonValueKind.False;
            if (!scalar)
            {
                throw ChainReturnSpec.Invalid(path + ".value", "'value' must be a number, a string or a boolean.", "Use 'missing' to test for an empty field.");
            }

            if (ordering && kind != JsonValueKind.Number)
            {
                throw ChainReturnSpec.Invalid(path + ".value", "lt, le, gt and ge compare numbers only.", "Use a number, or eq and ne for text.");
            }

            if (kind == JsonValueKind.String && ChainValues.IsMasked(condition.Value.Value))
            {
                throw ChainReturnSpec.Invalid(path + ".value", "a masked value cannot be compared.", "Masks of equal length are equal; compare an id or a number instead.");
            }
        }

        ChainResolvedTolerance? tolerance = null;
        if (condition.Tolerance is { } given)
        {
            if ((given.Absolute is null) == (given.Relative is null))
            {
                throw ChainReturnSpec.Invalid(path + ".tolerance", "give exactly one of 'absolute' and 'relative'.", "For example {\"relative\": 0.02} for 2 %.");
            }

            decimal amount = given.Absolute ?? given.Relative!.Value;
            if (amount < 0m || amount > MaxTolerance)
            {
                throw ChainReturnSpec.Invalid(path + ".tolerance", "a tolerance must be 0 to 1e9.", "Pass a non-negative tolerance.");
            }

            if (hasValue && condition.Value!.Value.ValueKind != JsonValueKind.Number)
            {
                throw ChainReturnSpec.Invalid(path + ".tolerance", "a tolerance applies to numbers only.", "Remove the tolerance, or compare with a number.");
            }

            tolerance = new ChainResolvedTolerance(amount, given.Relative is not null);
        }

        return new ChainConditionPlan(field, condition.Op, hasValue ? condition.Value!.Value.Clone() : null, other, tolerance);
    }

    private static void RefuseFreeTextAtStrict(PrivacyLevel privacy, string path, ChainReturnField field)
    {
        if (privacy == PrivacyLevel.Strict && field.Class == DataClass.FreeText)
        {
            throw ChainReturnSpec.Invalid(
                path,
                "this field is free text, masked at the strict privacy level, so it cannot be compared, joined or grouped.",
                "Masks of equal length compare equal: compare ids or numbers, or use 'exists' and 'missing'.");
        }
    }

    private static ChainReturnSource ResolveSource(string? reference, string path, IReadOnlyList<ChainStepResult> steps)
    {
        Match match = Regex.Match(
            reference ?? string.Empty,
            @"^\$(?<step>[0-9]+)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[(?:\d+|\*)\])+)$",
            RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            throw ChainReturnSpec.Invalid(path, "expected a reference such as '$1.data.items'.", "Reference the rows of a step: '$<step>.<path>', optionally with '[*]'.");
        }

        if (!int.TryParse(match.Groups["step"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int step)
            || step < 1
            || step > steps.Count)
        {
            throw ChainReturnSpec.Invalid(
                path,
                string.Format(CultureInfo.InvariantCulture, "the step must be 1 to {0}.", steps.Count),
                "Reference one of the steps of the chain.");
        }

        string raw = reference!;
        ChainStepResult result = steps[step - 1] ?? throw new ArgumentException("Step results must not be null.", nameof(steps));
        List<ReferenceSegment> segments = ReferencePath.Parse(raw, match.Groups["path"].Value, allowWildcard: true, ReturnReferenceErrors);
        List<JsonElement> rows;
        string prefix = ReferencePath.ToModelFieldPath(segments);
        if (ReferencePath.HasWildcard(segments))
        {
            rows = ReferencePath.EvaluateAll(raw, step, segments, result.Envelope, BimproxyLimits.MaxChainItemsPerStep, ReturnReferenceErrors);
        }
        else
        {
            JsonElement value = ReferencePath.EvaluateSingle(raw, step, segments, result.Envelope, ReturnReferenceErrors);
            if (value.ValueKind != JsonValueKind.Array)
            {
                throw ChainReturnSpec.Invalid(path, "the reference must reach an array of rows.", "Reference an array ('$1.data.items') or use '[*]'.");
            }

            if (value.GetArrayLength() > BimproxyLimits.MaxChainItemsPerStep)
            {
                throw ChainReturnRows.TooManyRows(path);
            }

            rows = value.EnumerateArray().ToList();
            prefix += "[]";
        }

        return new ChainReturnSource(rows, ChainFieldClasses.Tokenize(prefix), new ChainFieldClasses(result.ModelFields ?? []));
    }

    private static List<ChainReturnField> OutputFields(IReadOnlyList<string> paths, string path, List<ChainReturnSource> sources, List<string> aliases, FieldUse use)
    {
        var fields = new List<ChainReturnField>();
        var mirrors = new List<string[]>();
        for (int i = 0; i < paths.Count; i++)
        {
            ChainReturnField field = ResolveField(paths[i], Indexed(path, i), sources, aliases, use);
            foreach (string[] other in mirrors)
            {
                int shared = Math.Min(other.Length, field.Mirror.Length);
                if (other.Take(shared).SequenceEqual(field.Mirror.Take(shared), StringComparer.Ordinal))
                {
                    throw ChainReturnSpec.Invalid(Indexed(path, i), "a field is listed twice or inside another listed field.", "List each field once, and not both an object and one of its members.");
                }
            }

            mirrors.Add(field.Mirror);
            fields.Add(field);
        }

        return fields;
    }

    private static ChainReturnField ResolveField(string? text, string path, List<ChainReturnSource> sources, List<string> aliases, FieldUse use)
    {
        string raw = text ?? string.Empty;
        bool self = string.Equals(raw, ".", StringComparison.Ordinal);
        bool valid = use == FieldUse.Compared
            ? self || FieldPathPattern.IsMatch(raw)
            : PropertyPathPattern.IsMatch(raw);
        if (!valid)
        {
            throw ChainReturnSpec.Invalid(
                path,
                use == FieldUse.Compared
                    ? "expected a field path such as 'area', 'host.name' or 'parameters[0].value', or '.' for the row itself."
                    : "expected a field path of property names, such as 'area' or 'host.name'.",
                "Field paths are relative to a row; describe_tool gives the response shape.");
        }

        List<ReferenceSegment> segments = self ? [] : ReferencePath.Parse(raw, "." + raw, allowWildcard: false, ReturnReferenceErrors);
        int sourceIndex = 0;
        if (segments.Count > 0 && segments[0].Kind == ReferenceSegmentKind.Property)
        {
            int alias = aliases.IndexOf(segments[0].PropertyName!);
            if (alias >= 0)
            {
                sourceIndex = alias + 1;
                segments.RemoveAt(0);
            }
        }

        ChainReturnSource source = sources[sourceIndex];
        var tokens = new List<string>(source.Prefix);
        tokens.AddRange(ChainFieldClasses.Tokenize(ReferencePath.ToModelFieldPath(segments)));
        string[] mirror = self ? [] : ChainFieldClasses.Tokenize(raw);
        return new ChainReturnField(raw, sourceIndex, segments, tokens, source.Classes.ClassOf(tokens), source.Classes.FieldsUnder(tokens), mirror);
    }

    private static string Indexed(string path, int index) =>
        path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
}
