// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.References;

namespace BIMproxy.Core.Chains;

/// <summary>The merged, anonymized response of one chain step, with the model fields of its tool.</summary>
/// <param name="Envelope">Response envelope as the add-in rendered it (<c>data</c>, <c>document</c>, <c>modelVersion</c>...), pages and splits merged.</param>
/// <param name="ModelFields">Model fields of the step's tool (<c>ToolDescriptor.ModelFields</c>), paths relative to the envelope.</param>
public sealed record ChainStepResult(JsonElement Envelope, IReadOnlyList<ModelField> ModelFields);

/// <summary>The result of a <c>return</c> clause.</summary>
/// <param name="Data">The derived data: <c>rows</c>, <c>groups</c> or totals, with counters.</param>
/// <param name="ModelFields">
/// Fields of <paramref name="Data"/> that are copies of model text, with the class of their source field (paths relative
/// to <paramref name="Data"/>, <c>rows[].host.name</c>). Every other string of <paramref name="Data"/> is a copy of a
/// non-model value of an input (an id, a BIMproxy constant); every number is a copy or a computed Technical number.
/// </param>
public sealed record ChainReturnResult(JsonElement Data, IReadOnlyList<ModelField> ModelFields);

/// <summary>
/// Evaluates the <c>return</c> clause of <c>read_chain</c> over the step results (ADR 0030 §1, §3). Pure and
/// deterministic: rows keep the order of their source, groups the order of their first row. Builds no string: every
/// string of the output is copied from an input value, every number is copied or computed. Fields of the output keep
/// the data class of their source field; at <see cref="PrivacyLevel.Strict"/> a comparison, join or grouping on a
/// <see cref="DataClass.FreeText"/> field is refused, because masks of equal length would compare equal.
/// </summary>
/// <remarks>
/// A row whose compared value is masked or of another JSON type than the other operand cannot be compared: it is
/// dropped and counted in <c>incomparable</c>. A missing or null value never satisfies a comparison (only
/// <c>missing</c>). Values ignored by <c>sum</c>, <c>min</c> and <c>max</c> (missing, not a number) are counted in
/// <c>skippedValues</c>.
/// </remarks>
public static class ChainReturnEvaluator
{
    private const decimal MaxTolerance = 1_000_000_000m;
    private const decimal MaxExactOperand = 1_000_000_000_000_000_000m;
    private const decimal MaxExactSum = 10_000_000_000_000_000_000_000_000m;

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

    /// <summary>Evaluates a <c>return</c> clause.</summary>
    /// <param name="spec">The clause.</param>
    /// <param name="steps">Merged results of every step, in step order.</param>
    /// <param name="privacy">Active anonymization level of the step results.</param>
    /// <returns>The derived data and its model fields.</returns>
    public static ChainReturnResult Evaluate(ChainReturnSpec spec, IReadOnlyList<ChainStepResult> steps, PrivacyLevel privacy)
    {
        if (spec is null)
        {
            throw new ArgumentNullException(nameof(spec));
        }

        if (steps is null)
        {
            throw new ArgumentNullException(nameof(steps));
        }

        Plan plan = BuildPlan(spec, steps, privacy);
        var counters = new Counters();
        List<Row> rows = plan.Base.Rows.Select(r => new Row(r, plan.Joins.Count)).ToList();
        for (int j = 0; j < plan.Joins.Count; j++)
        {
            rows = ApplyJoin(rows, j, plan.Joins[j], counters);
        }

        rows = rows.Where(row => Matches(row, plan.Conditions, counters)).ToList();

        using var buffer = new MemoryStream();
        var modelFields = new List<ModelField>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (plan.GroupBy.Count > 0)
            {
                WriteGroups(writer, plan, rows, counters, modelFields);
            }
            else if (plan.HasAggregates)
            {
                WriteTotals(writer, plan, rows, counters);
            }
            else
            {
                WriteRows(writer, plan, rows, counters, modelFields);
            }
        }

        using JsonDocument parsed = JsonDocument.Parse(buffer.ToArray());
        return new ChainReturnResult(parsed.RootElement.Clone(), Distinct(modelFields));
    }

    private static Plan BuildPlan(ChainReturnSpec spec, IReadOnlyList<ChainStepResult> steps, PrivacyLevel privacy)
    {
        Source baseSource = ResolveSource(spec.From, "return.from", steps);
        var sources = new List<Source> { baseSource };
        var aliases = new List<string>();
        var joins = new List<JoinPlan>();
        for (int j = 0; j < spec.Joins.Count; j++)
        {
            ChainJoin join = spec.Joins[j] ?? throw ChainReturnSpec.Invalid(Indexed("return.join", j), "a join must not be null.", "Remove the null entry.");
            string path = Indexed("return.join", j);
            if (join.As is null || !Identifier.IsMatch(join.As) || aliases.Contains(join.As, StringComparer.Ordinal))
            {
                throw ChainReturnSpec.Invalid(path + ".as", "'as' must be a new identifier.", "Name each join once, for example 'host' or 'sheet'.");
            }

            Source source = ResolveSource(join.From, path + ".from", steps);
            Field on = ResolveField(join.On, path + ".on", sources, aliases, FieldUse.Compared);
            Field equals = ResolveField(join.EqualsField, path + ".equals", [source], [], FieldUse.Compared);
            RefuseFreeTextAtStrict(privacy, path + ".on", on);
            RefuseFreeTextAtStrict(privacy, path + ".equals", equals);
            joins.Add(new JoinPlan(source, on, equals, join.Kind, join.As));
            sources.Add(source);
            aliases.Add(join.As);
        }

        var conditions = new List<ConditionPlan>();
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

        List<Field> groupBy = OutputFields(spec.GroupBy, "return.groupBy", sources, aliases, FieldUse.Grouped);
        for (int i = 0; i < groupBy.Count; i++)
        {
            RefuseFreeTextAtStrict(privacy, Indexed("return.groupBy", i), groupBy[i]);
        }

        return new Plan(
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

    private static ConditionPlan PlanCondition(
        ChainCondition condition,
        string path,
        List<Source> sources,
        List<string> aliases,
        PrivacyLevel privacy)
    {
        bool presence = condition.Op is ChainComparison.Exists or ChainComparison.Missing;
        bool ordering = condition.Op is ChainComparison.Lt or ChainComparison.Le or ChainComparison.Gt or ChainComparison.Ge;
        if (!Enum.IsDefined(typeof(ChainComparison), condition.Op))
        {
            throw ChainReturnSpec.Invalid(path + ".op", "unknown operator.", "Use eq, ne, lt, le, gt, ge, exists or missing.");
        }

        Field field = ResolveField(condition.Field, path + ".field", sources, aliases, FieldUse.Compared);
        bool hasValue = condition.Value is { ValueKind: not JsonValueKind.Undefined };
        bool hasOther = condition.OtherField is not null;
        if (presence)
        {
            if (hasValue || hasOther || condition.Tolerance is not null)
            {
                throw ChainReturnSpec.Invalid(path, "'exists' and 'missing' take no value, otherField or tolerance.", "Remove them, or use a comparison operator.");
            }

            return new ConditionPlan(field, condition.Op, null, null, null);
        }

        if (hasValue == hasOther)
        {
            throw ChainReturnSpec.Invalid(path, "give exactly one of 'value' and 'otherField'.", "Compare the field with a constant ('value') or with another field ('otherField').");
        }

        RefuseFreeTextAtStrict(privacy, path + ".field", field);
        Field? other = null;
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

        ResolvedTolerance? tolerance = null;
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

            tolerance = new ResolvedTolerance(amount, given.Relative is not null);
        }

        return new ConditionPlan(field, condition.Op, hasValue ? condition.Value!.Value.Clone() : null, other, tolerance);
    }

    private static void RefuseFreeTextAtStrict(PrivacyLevel privacy, string path, Field field)
    {
        if (privacy == PrivacyLevel.Strict && field.Class == DataClass.FreeText)
        {
            throw ChainReturnSpec.Invalid(
                path,
                "this field is free text, masked at the strict privacy level, so it cannot be compared, joined or grouped.",
                "Masks of equal length compare equal: compare ids or numbers, or use 'exists' and 'missing'.");
        }
    }

    private static Source ResolveSource(string? reference, string path, IReadOnlyList<ChainStepResult> steps)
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
                throw TooManyRows(path);
            }

            rows = value.EnumerateArray().ToList();
            prefix += "[]";
        }

        return new Source(rows, ChainFieldClasses.Tokenize(prefix), new ChainFieldClasses(result.ModelFields ?? []));
    }

    private static List<Field> OutputFields(IReadOnlyList<string> paths, string path, List<Source> sources, List<string> aliases, FieldUse use)
    {
        var fields = new List<Field>();
        var mirrors = new List<string[]>();
        for (int i = 0; i < paths.Count; i++)
        {
            Field field = ResolveField(paths[i], Indexed(path, i), sources, aliases, use);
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

    private static Field ResolveField(string? text, string path, List<Source> sources, List<string> aliases, FieldUse use)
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

        Source source = sources[sourceIndex];
        var tokens = new List<string>(source.Prefix);
        tokens.AddRange(ChainFieldClasses.Tokenize(ReferencePath.ToModelFieldPath(segments)));
        string[] mirror = self ? [] : ChainFieldClasses.Tokenize(raw);
        return new Field(raw, sourceIndex, segments, tokens, source.Classes.ClassOf(tokens), source.Classes.FieldsUnder(tokens), mirror);
    }

    private static List<Row> ApplyJoin(List<Row> rows, int joinIndex, JoinPlan join, Counters counters)
    {
        var index = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        foreach (JsonElement candidate in join.Source.Rows)
        {
            if (!TryGet(candidate, join.EqualsField.Segments, out JsonElement key) || key.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            string? canonical = ChainValues.KeyOf(key);
            if (canonical is null)
            {
                counters.Incomparable++;
                continue;
            }

            if (!index.TryGetValue(canonical, out List<JsonElement>? bucket))
            {
                bucket = [];
                index.Add(canonical, bucket);
            }

            bucket.Add(candidate);
        }

        var output = new List<Row>();
        foreach (Row row in rows)
        {
            List<JsonElement>? matches = null;
            if (TryGet(row, join.On, out JsonElement key) && key.ValueKind != JsonValueKind.Null)
            {
                string? canonical = ChainValues.KeyOf(key);
                if (canonical is null)
                {
                    counters.Incomparable++;
                    continue;
                }

                index.TryGetValue(canonical, out matches);
            }

            if (join.Kind == ChainJoinKind.Anti)
            {
                if (matches is null)
                {
                    Add(output, row);
                }

                continue;
            }

            if (matches is null)
            {
                if (join.Kind == ChainJoinKind.Left)
                {
                    Add(output, row);
                }

                continue;
            }

            foreach (JsonElement match in matches)
            {
                Add(output, row.With(joinIndex, match));
            }
        }

        return output;
    }

    private static void Add(List<Row> rows, Row row)
    {
        if (rows.Count >= BimproxyLimits.MaxChainItemsPerStep)
        {
            throw TooManyRows("return.join");
        }

        rows.Add(row);
    }

    private static bool Matches(Row row, List<ConditionPlan> conditions, Counters counters)
    {
        foreach (ConditionPlan condition in conditions)
        {
            bool found = TryGet(row, condition.Field, out JsonElement left);
            if (condition.Op is ChainComparison.Exists or ChainComparison.Missing)
            {
                bool empty = !found
                    || left.ValueKind == JsonValueKind.Null
                    || (left.ValueKind == JsonValueKind.String && (left.GetString() ?? string.Empty).Length == 0)
                    || ChainValues.IsMaskOfEmpty(left);
                if (empty != (condition.Op == ChainComparison.Missing))
                {
                    return false;
                }

                continue;
            }

            JsonElement right;
            bool rightFound = condition.Other is null
                ? (right = condition.Value!.Value).ValueKind != JsonValueKind.Undefined
                : TryGet(row, condition.Other, out right);
            if (!found || !rightFound || left.ValueKind == JsonValueKind.Null || right.ValueKind == JsonValueKind.Null)
            {
                return false;
            }

            bool? result = Compare(left, right, condition.Op, condition.Tolerance);
            if (result is null)
            {
                counters.Incomparable++;
                return false;
            }

            if (!result.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static bool? Compare(JsonElement left, JsonElement right, ChainComparison op, ResolvedTolerance? tolerance)
    {
        if (ChainValues.IsMasked(left) || ChainValues.IsMasked(right))
        {
            return null;
        }

        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
        {
            return CompareNumbers(ChainValues.NumberOf(left), ChainValues.NumberOf(right), op, tolerance);
        }

        bool sameKind = left.ValueKind == right.ValueKind
            || (left.ValueKind is JsonValueKind.True or JsonValueKind.False && right.ValueKind is JsonValueKind.True or JsonValueKind.False);
        if (!sameKind || tolerance is not null || op is not (ChainComparison.Eq or ChainComparison.Ne))
        {
            return null;
        }

        string? leftKey = ChainValues.KeyOf(left);
        string? rightKey = ChainValues.KeyOf(right);
        if (leftKey is null || rightKey is null)
        {
            return null;
        }

        return string.Equals(leftKey, rightKey, StringComparison.Ordinal) == (op == ChainComparison.Eq);
    }

    private static bool CompareNumbers(ChainNumber a, ChainNumber b, ChainComparison op, ResolvedTolerance? tolerance)
    {
        bool exact = a.IsExact && b.IsExact
            && Math.Abs(a.Exact) <= MaxExactOperand
            && Math.Abs(b.Exact) <= MaxExactOperand;
        if (exact)
        {
            decimal t = tolerance is null ? 0m : tolerance.IsRelative ? tolerance.Amount * Math.Abs(b.Exact) : tolerance.Amount;
            decimal difference = a.Exact - b.Exact;
            return op switch
            {
                ChainComparison.Eq => Math.Abs(difference) <= t,
                ChainComparison.Ne => Math.Abs(difference) > t,
                ChainComparison.Lt => difference < -t,
                ChainComparison.Le => difference <= t,
                ChainComparison.Gt => difference > t,
                _ => difference >= -t,
            };
        }

        double x = a.Approximate, y = b.Approximate;
        double tol = tolerance is null ? 0d : tolerance.IsRelative ? (double)tolerance.Amount * Math.Abs(y) : (double)tolerance.Amount;
        double diff = x - y;
        return op switch
        {
            ChainComparison.Eq => Math.Abs(diff) <= tol,
            ChainComparison.Ne => Math.Abs(diff) > tol,
            ChainComparison.Lt => diff < -tol,
            ChainComparison.Le => diff <= tol,
            ChainComparison.Gt => diff > tol,
            _ => diff >= -tol,
        };
    }

    private static void WriteRows(Utf8JsonWriter writer, Plan plan, List<Row> rows, Counters counters, List<ModelField> modelFields)
    {
        int returned = plan.Limit is { } limit ? Math.Min(limit, rows.Count) : rows.Count;
        var outputAliases = new List<int>();
        for (int j = 0; j < plan.Joins.Count; j++)
        {
            if (plan.Joins[j].Kind != ChainJoinKind.Anti)
            {
                outputAliases.Add(j);
            }
        }

        writer.WriteStartObject();
        writer.WriteStartArray("rows");
        for (int i = 0; i < returned; i++)
        {
            Row row = rows[i];
            if (plan.Select.Count > 0)
            {
                WriteMirror(writer, row, plan.Select);
            }
            else if (outputAliases.Count == 0)
            {
                row.Base.WriteTo(writer);
            }
            else
            {
                if (row.Base.ValueKind != JsonValueKind.Object)
                {
                    throw ChainReturnSpec.Invalid("return.select", "the rows are not objects, so joined rows cannot be added to them.", "List the fields to return in 'select'.");
                }

                writer.WriteStartObject();
                foreach (JsonProperty property in row.Base.EnumerateObject())
                {
                    if (!outputAliases.Any(j => string.Equals(plan.Joins[j].Alias, property.Name, StringComparison.Ordinal)))
                    {
                        property.WriteTo(writer);
                    }
                }

                foreach (int j in outputAliases)
                {
                    writer.WritePropertyName(plan.Joins[j].Alias);
                    if (row.Joined[j] is { } joined)
                    {
                        joined.WriteTo(writer);
                    }
                    else
                    {
                        writer.WriteNullValue();
                    }
                }

                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        writer.WriteNumber("total", rows.Count);
        writer.WriteNumber("returned", returned);
        writer.WriteBoolean("truncated", returned < rows.Count);
        writer.WriteNumber("incomparable", counters.Incomparable);
        writer.WriteEndObject();

        if (plan.Select.Count > 0)
        {
            AddMirrorFields(modelFields, "rows[]", plan.Select);
            return;
        }

        IReadOnlyList<ChainFieldClasses.NestedField> baseFields = plan.Base.Classes.FieldsUnder(plan.Base.Prefix);
        foreach (ChainFieldClasses.NestedField field in baseFields)
        {
            string[] suffix = ChainFieldClasses.Tokenize(field.Suffix);
            bool shadowed = suffix.Length > 0
                && outputAliases.Any(j => string.Equals(plan.Joins[j].Alias, suffix[0], StringComparison.Ordinal));
            if (!shadowed)
            {
                modelFields.Add(new ModelField(Append("rows[]", field.Suffix), field.Class));
            }
        }

        foreach (int j in outputAliases)
        {
            JoinPlan join = plan.Joins[j];
            foreach (ChainFieldClasses.NestedField field in join.Source.Classes.FieldsUnder(join.Source.Prefix))
            {
                modelFields.Add(new ModelField(Append("rows[]." + join.Alias, field.Suffix), field.Class));
            }
        }
    }

    private static void WriteGroups(Utf8JsonWriter writer, Plan plan, List<Row> rows, Counters counters, List<ModelField> modelFields)
    {
        var groups = new List<Group>();
        var byKey = new Dictionary<string, Group>(StringComparer.Ordinal);
        var keyBuilder = new StringBuilder();
        foreach (Row row in rows)
        {
            keyBuilder.Clear();
            bool comparable = true;
            foreach (Field field in plan.GroupBy)
            {
                string component = "null";
                if (TryGet(row, field, out JsonElement value) && value.ValueKind != JsonValueKind.Null)
                {
                    string? key = ChainValues.KeyOf(value);
                    if (key is null)
                    {
                        comparable = false;
                        break;
                    }

                    component = key;
                }

                keyBuilder.Append(component.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(component);
            }

            if (!comparable)
            {
                counters.Incomparable++;
                continue;
            }

            string groupKey = keyBuilder.ToString();
            if (!byKey.TryGetValue(groupKey, out Group? group))
            {
                group = new Group(row, plan);
                byKey.Add(groupKey, group);
                groups.Add(group);
            }

            group.Add(row, plan, counters);
        }

        int returned = plan.Limit is { } limit ? Math.Min(limit, groups.Count) : groups.Count;
        writer.WriteStartObject();
        writer.WriteStartArray("groups");
        for (int i = 0; i < returned; i++)
        {
            Group group = groups[i];
            writer.WriteStartObject();
            writer.WritePropertyName("key");
            WriteMirror(writer, group.First, plan.GroupBy);
            group.WriteAggregates(writer, plan);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteNumber("total", groups.Count);
        writer.WriteNumber("returned", returned);
        writer.WriteBoolean("truncated", returned < groups.Count);
        writer.WriteNumber("incomparable", counters.Incomparable);
        writer.WriteNumber("skippedValues", counters.SkippedValues);
        writer.WriteEndObject();
        AddMirrorFields(modelFields, "groups[].key", plan.GroupBy);
    }

    private static void WriteTotals(Utf8JsonWriter writer, Plan plan, List<Row> rows, Counters counters)
    {
        Group? total = null;
        foreach (Row row in rows)
        {
            total ??= new Group(row, plan);
            total.Add(row, plan, counters);
        }

        writer.WriteStartObject();
        (total ?? Group.Empty(plan)).WriteAggregates(writer, plan);
        writer.WriteNumber("incomparable", counters.Incomparable);
        writer.WriteNumber("skippedValues", counters.SkippedValues);
        writer.WriteEndObject();
    }

    private static void WriteMirror(Utf8JsonWriter writer, Row row, List<Field> fields) =>
        WriteMirrorLevel(writer, fields, 0, field => TryGet(row, field, out JsonElement value) ? value : null);

    private static void WriteMirrorLevel(Utf8JsonWriter writer, IEnumerable<Field> fields, int depth, Func<Field, JsonElement?> valueOf)
    {
        writer.WriteStartObject();
        foreach (IGrouping<string, Field> member in fields.GroupBy(f => f.Mirror[depth], StringComparer.Ordinal))
        {
            writer.WritePropertyName(member.Key);
            Field first = member.First();
            if (first.Mirror.Length == depth + 1)
            {
                if (valueOf(first) is { } value)
                {
                    value.WriteTo(writer);
                }
                else
                {
                    writer.WriteNullValue();
                }
            }
            else
            {
                WriteMirrorLevel(writer, member, depth + 1, valueOf);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteNumberMirror(Utf8JsonWriter writer, string name, List<Field> fields, Func<Field, JsonElement?> valueOf)
    {
        if (fields.Count == 0)
        {
            return;
        }

        writer.WritePropertyName(name);
        WriteMirrorLevel(writer, fields, 0, valueOf);
    }

    private static void AddMirrorFields(List<ModelField> modelFields, string prefix, List<Field> fields)
    {
        foreach (Field field in fields)
        {
            string path = prefix + "." + ChainFieldClasses.Join(field.Mirror);
            foreach (ChainFieldClasses.NestedField nested in field.Nested)
            {
                modelFields.Add(new ModelField(Append(path, nested.Suffix), nested.Class));
            }
        }
    }

    private static string Append(string path, string suffix) =>
        suffix.Length == 0 ? path : suffix.StartsWith("[]", StringComparison.Ordinal) ? path + suffix : path + "." + suffix;

    private static List<ModelField> Distinct(List<ModelField> fields)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ModelField>();
        foreach (ModelField field in fields)
        {
            if (seen.Add(field.Path + "|" + ((int)field.Class).ToString(CultureInfo.InvariantCulture)))
            {
                result.Add(field);
            }
        }

        return result;
    }

    private static bool TryGet(Row row, Field field, out JsonElement value)
    {
        if (field.SourceIndex == 0)
        {
            return TryGet(row.Base, field.Segments, out value);
        }

        if (row.Joined[field.SourceIndex - 1] is { } joined)
        {
            return TryGet(joined, field.Segments, out value);
        }

        value = default;
        return false;
    }

    private static bool TryGet(JsonElement root, IReadOnlyList<ReferenceSegment> segments, out JsonElement value)
    {
        value = root;
        foreach (ReferenceSegment segment in segments)
        {
            if (segment.Kind == ReferenceSegmentKind.Index)
            {
                if (value.ValueKind != JsonValueKind.Array || segment.Index >= value.GetArrayLength())
                {
                    return false;
                }

                value = value[segment.Index];
            }
            else if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment.PropertyName!, out value))
            {
                return false;
            }
        }

        return true;
    }

    private static BimproxyException TooManyRows(string path) =>
        new(
            ErrorCodes.LimitExceeded,
            string.Format(
                CultureInfo.InvariantCulture,
                "The rows at '{0}' exceed the limit of {1} items per step.",
                path,
                BimproxyLimits.MaxChainItemsPerStep),
            "Narrow the steps (filters, category, level) so that each step handles at most this many items.",
            ErrorDetails.Technical(("path", path)));

    private static string Indexed(string path, int index) =>
        path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";

    private enum FieldUse
    {
        Compared,
        Grouped,
        Aggregated,
        Selected,
    }

    private sealed record Source(List<JsonElement> Rows, string[] Prefix, ChainFieldClasses Classes);

    private sealed record Field(
        string Raw,
        int SourceIndex,
        List<ReferenceSegment> Segments,
        List<string> Tokens,
        DataClass? Class,
        IReadOnlyList<ChainFieldClasses.NestedField> Nested,
        string[] Mirror);

    private sealed record JoinPlan(Source Source, Field On, Field EqualsField, ChainJoinKind Kind, string Alias);

    private sealed record ResolvedTolerance(decimal Amount, bool IsRelative);

    private sealed record ConditionPlan(Field Field, ChainComparison Op, JsonElement? Value, Field? Other, ResolvedTolerance? Tolerance);

    private sealed record Plan(
        Source Base,
        List<JoinPlan> Joins,
        List<ConditionPlan> Conditions,
        List<Field> GroupBy,
        bool Count,
        List<Field> Sum,
        List<Field> Min,
        List<Field> Max,
        List<Field> Select,
        int? Limit,
        bool HasAggregates);

    private sealed class Counters
    {
        public int Incomparable { get; set; }

        public int SkippedValues { get; set; }
    }

    private sealed class Row
    {
        public Row(JsonElement baseRow, int joinCount)
        {
            Base = baseRow;
            Joined = new JsonElement?[joinCount];
        }

        private Row(JsonElement baseRow, JsonElement?[] joined)
        {
            Base = baseRow;
            Joined = joined;
        }

        public JsonElement Base { get; }

        public JsonElement?[] Joined { get; }

        public Row With(int joinIndex, JsonElement joined)
        {
            var copy = (JsonElement?[])Joined.Clone();
            copy[joinIndex] = joined;
            return new Row(Base, copy);
        }
    }

    private sealed class Group
    {
        private readonly SumAccumulator[] _sums;
        private readonly JsonElement?[] _mins;
        private readonly JsonElement?[] _maxs;
        private int _count;

        public Group(Row first, Plan plan)
        {
            First = first;
            _sums = plan.Sum.Select(_ => new SumAccumulator()).ToArray();
            _mins = new JsonElement?[plan.Min.Count];
            _maxs = new JsonElement?[plan.Max.Count];
        }

        public Row First { get; }

        public static Group Empty(Plan plan) => new(new Row(default, plan.Joins.Count), plan);

        public void Add(Row row, Plan plan, Counters counters)
        {
            _count++;
            for (int i = 0; i < plan.Sum.Count; i++)
            {
                if (TryNumber(row, plan.Sum[i], counters, out JsonElement value))
                {
                    _sums[i].Add(ChainValues.NumberOf(value));
                }
            }

            Extreme(row, plan.Min, _mins, counters, keepLower: true);
            Extreme(row, plan.Max, _maxs, counters, keepLower: false);
        }

        public void WriteAggregates(Utf8JsonWriter writer, Plan plan)
        {
            if (plan.Count)
            {
                writer.WriteNumber("count", _count);
            }

            WriteNumberMirror(writer, "sum", plan.Sum, field => _sums[plan.Sum.IndexOf(field)].ToJson());
            WriteNumberMirror(writer, "min", plan.Min, field => _mins[plan.Min.IndexOf(field)]);
            WriteNumberMirror(writer, "max", plan.Max, field => _maxs[plan.Max.IndexOf(field)]);
        }

        private static void Extreme(Row row, List<Field> fields, JsonElement?[] current, Counters counters, bool keepLower)
        {
            for (int i = 0; i < fields.Count; i++)
            {
                if (!TryNumber(row, fields[i], counters, out JsonElement value))
                {
                    continue;
                }

                if (current[i] is not { } best)
                {
                    current[i] = value;
                    continue;
                }

                int order = ChainValues.NumberOf(value).CompareTo(ChainValues.NumberOf(best));
                if (keepLower ? order < 0 : order > 0)
                {
                    current[i] = value;
                }
            }
        }

        private static bool TryNumber(Row row, Field field, Counters counters, out JsonElement value)
        {
            if (TryGet(row, field, out value) && value.ValueKind == JsonValueKind.Number)
            {
                return true;
            }

            counters.SkippedValues++;
            return false;
        }
    }

    private sealed class SumAccumulator
    {
        private decimal _exact;
        private double _approximate;
        private bool _isExact = true;

        public void Add(ChainNumber number)
        {
            if (_isExact && number.IsExact && Math.Abs(_exact) <= MaxExactSum && Math.Abs(number.Exact) <= MaxExactSum)
            {
                _exact += number.Exact;
                _approximate = (double)_exact;
                return;
            }

            _isExact = false;
            _approximate += number.Approximate;
        }

        public JsonElement? ToJson()
        {
            if (!_isExact && (double.IsInfinity(_approximate) || double.IsNaN(_approximate)))
            {
                return null;
            }

            string text = _isExact
                ? (_exact / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture)
                : _approximate.ToString("R", CultureInfo.InvariantCulture);
            using JsonDocument document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
    }
}
