// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Chains;

/// <summary>How a join keeps the rows of the chain (ADR 0030 §1).</summary>
public enum ChainJoinKind
{
    /// <summary>One output row per matching pair; rows without a match are dropped.</summary>
    Inner = 0,

    /// <summary>Like <see cref="Inner"/>, but a row without a match is kept once, its joined fields missing.</summary>
    Left = 1,

    /// <summary>Only the rows without any match are kept (views not on a sheet); the join adds no field.</summary>
    Anti = 2,
}

/// <summary>Comparison of a <c>where</c> condition.</summary>
public enum ChainComparison
{
    /// <summary>Equal (numbers within the tolerance, strings ordinal, booleans).</summary>
    Eq = 0,

    /// <summary>Not equal (numbers beyond the tolerance).</summary>
    Ne = 1,

    /// <summary>Less than (numbers only).</summary>
    Lt = 2,

    /// <summary>Less than or equal (numbers only).</summary>
    Le = 3,

    /// <summary>Greater than (numbers only).</summary>
    Gt = 4,

    /// <summary>Greater than or equal (numbers only).</summary>
    Ge = 5,

    /// <summary>The field has a value: present, not null, not an empty string.</summary>
    Exists = 6,

    /// <summary>The field has no value: absent, null or an empty string.</summary>
    Missing = 7,
}

/// <summary>
/// Tolerance of a numeric comparison; exactly one member is set. With a tolerance <c>t</c> (the absolute value, or the
/// relative value times <c>|right operand|</c>): <c>eq</c> is <c>|a-b| &lt;= t</c>, <c>ne</c> is <c>|a-b| &gt; t</c>,
/// <c>lt</c> is <c>a &lt; b-t</c>, <c>le</c> is <c>a &lt;= b+t</c>, <c>gt</c> is <c>a &gt; b+t</c>, <c>ge</c> is <c>a &gt;= b-t</c>.
/// </summary>
/// <param name="Absolute">Absolute tolerance, in the unit of the values, 0 to 1e9.</param>
/// <param name="Relative">Relative tolerance (0.02 = 2 % of the right operand), 0 to 1e9.</param>
public sealed record ChainTolerance(decimal? Absolute, decimal? Relative);

/// <summary>A <c>where</c> condition: a field against a constant or another field.</summary>
/// <param name="Field">Field path in the row (<c>area</c>, <c>host.name</c>, <c>parameters[0].value</c>, or <c>.</c> for the row itself).</param>
/// <param name="Op">Comparison.</param>
/// <param name="Value">Constant right operand (number, string or boolean), or null.</param>
/// <param name="OtherField">Field right operand, or null. Exactly one of <paramref name="Value"/> and this, except for exists and missing (neither).</param>
/// <param name="Tolerance">Optional numeric tolerance.</param>
public sealed record ChainCondition(
    string Field,
    ChainComparison Op,
    JsonElement? Value = null,
    string? OtherField = null,
    ChainTolerance? Tolerance = null);

/// <summary>A join of the rows of the chain with the rows of another step, on an id field.</summary>
/// <param name="From">Reference to the joined rows (<c>$2.data.items</c> or <c>$2.data.items[*]</c>).</param>
/// <param name="On">Field of the chain row (may name an earlier join alias).</param>
/// <param name="EqualsField">Field of the joined row that must equal <paramref name="On"/>.</param>
/// <param name="As">Alias under which the joined row's fields are read (<c>host.name</c>); an identifier.</param>
/// <param name="Kind">Join kind.</param>
public sealed record ChainJoin(string From, string On, string EqualsField, string As, ChainJoinKind Kind = ChainJoinKind.Inner);

/// <summary>
/// The <c>return</c> clause of <c>read_chain</c> (ADR 0030 §1). Evaluated in this order: <see cref="From"/>,
/// <see cref="Joins"/>, <see cref="Where"/> (all conditions must hold), then either <see cref="GroupBy"/> with the
/// aggregates, the aggregates alone (totals), or <see cref="Select"/>; then <see cref="Limit"/>. Operators come from
/// fixed enumerations and every field path from this clause: nothing is ever read from model text as a field,
/// operator or tool name (threat T2).
/// </summary>
public sealed record ChainReturnSpec
{
    /// <summary>Gets the reference to the base rows (<c>$3.data.items</c>, or with <c>[*]</c>).</summary>
    public string From { get; init; } = string.Empty;

    /// <summary>Gets the joins, applied in order.</summary>
    public IReadOnlyList<ChainJoin> Joins { get; init; } = [];

    /// <summary>Gets the conditions, all of which must hold.</summary>
    public IReadOnlyList<ChainCondition> Where { get; init; } = [];

    /// <summary>Gets the grouping fields (property paths only).</summary>
    public IReadOnlyList<string> GroupBy { get; init; } = [];

    /// <summary>Gets a value indicating whether rows are counted (per group, or in total).</summary>
    public bool Count { get; init; }

    /// <summary>Gets the numeric fields to sum (property paths only).</summary>
    public IReadOnlyList<string> Sum { get; init; } = [];

    /// <summary>Gets the numeric fields whose minimum is returned (property paths only).</summary>
    public IReadOnlyList<string> Min { get; init; } = [];

    /// <summary>Gets the numeric fields whose maximum is returned (property paths only).</summary>
    public IReadOnlyList<string> Max { get; init; } = [];

    /// <summary>Gets the fields of each returned row (property paths only); empty returns whole rows.</summary>
    public IReadOnlyList<string> Select { get; init; } = [];

    /// <summary>Gets the most rows or groups returned, or null for all.</summary>
    public int? Limit { get; init; }

    /// <summary>
    /// Reads a <c>return</c> clause from JSON. Unknown properties are refused; operator and join kind names are
    /// looked up in fixed tables only.
    /// </summary>
    /// <param name="json">The clause.</param>
    /// <returns>The clause.</returns>
    public static ChainReturnSpec Parse(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.String)
        {
            throw Invalid(
                "return",
                "expected a JSON object, got a string.",
                "Pass 'return' as a JSON object, not as text holding JSON: \"return\": {\"from\": \"$1.data.items\", \"count\": true}.");
        }

        RequireObject(json, "return");
        string from = string.Empty;
        var joins = new List<ChainJoin>();
        var where = new List<ChainCondition>();
        IReadOnlyList<string> groupBy = [], sum = [], min = [], max = [], select = [];
        bool count = false;
        int? limit = null;
        foreach (JsonProperty property in json.EnumerateObject())
        {
            string path = "return." + property.Name;
            switch (property.Name)
            {
                case "from":
                    from = ReadString(property.Value, path);
                    break;
                case "join":
                    int j = 0;
                    foreach (JsonElement item in ReadArray(property.Value, path))
                    {
                        joins.Add(ParseJoin(item, Indexed(path, j++)));
                    }

                    break;
                case "where":
                    int w = 0;
                    foreach (JsonElement item in ReadArray(property.Value, path))
                    {
                        where.Add(ParseCondition(item, Indexed(path, w++)));
                    }

                    break;
                case "groupBy":
                    groupBy = ReadStrings(property.Value, path);
                    break;
                case "count":
                    count = ReadBoolean(property.Value, path);
                    break;
                case "sum":
                    sum = ReadStrings(property.Value, path);
                    break;
                case "min":
                    min = ReadStrings(property.Value, path);
                    break;
                case "max":
                    max = ReadStrings(property.Value, path);
                    break;
                case "select":
                    select = ReadStrings(property.Value, path);
                    break;
                case "limit":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int value))
                    {
                        throw Invalid(path, "'limit' must be an integer.", "Pass a whole number of rows or groups.");
                    }

                    limit = value;
                    break;
                default:
                    throw Unknown(path, "from, join, where, groupBy, count, sum, min, max, select, limit");
            }
        }

        return new ChainReturnSpec
        {
            From = from,
            Joins = joins,
            Where = where,
            GroupBy = groupBy,
            Count = count,
            Sum = sum,
            Min = min,
            Max = max,
            Select = select,
            Limit = limit,
        };
    }

    internal static BimproxyException Invalid(string path, string message, string hint) =>
        new(
            ErrorCodes.InvalidArguments,
            "Invalid read_chain return clause at '" + path + "': " + message,
            hint,
            ErrorDetails.Technical(("path", path)));

    private static ChainJoin ParseJoin(JsonElement json, string path)
    {
        RequireObject(json, path);
        string from = string.Empty, on = string.Empty, equals = string.Empty, alias = string.Empty;
        ChainJoinKind kind = ChainJoinKind.Inner;
        foreach (JsonProperty property in json.EnumerateObject())
        {
            string propertyPath = path + "." + property.Name;
            switch (property.Name)
            {
                case "from":
                    from = ReadString(property.Value, propertyPath);
                    break;
                case "on":
                    on = ReadString(property.Value, propertyPath);
                    break;
                case "equals":
                    equals = ReadString(property.Value, propertyPath);
                    break;
                case "as":
                    alias = ReadString(property.Value, propertyPath);
                    break;
                case "kind":
                    kind = ReadString(property.Value, propertyPath) switch
                    {
                        "inner" => ChainJoinKind.Inner,
                        "left" => ChainJoinKind.Left,
                        "anti" => ChainJoinKind.Anti,
                        _ => throw Invalid(propertyPath, "unknown join kind.", "Use 'inner', 'left' or 'anti'."),
                    };
                    break;
                default:
                    throw Unknown(propertyPath, "from, on, equals, as, kind");
            }
        }

        return new ChainJoin(from, on, equals, alias, kind);
    }

    private static ChainCondition ParseCondition(JsonElement json, string path)
    {
        RequireObject(json, path);
        string field = string.Empty;
        string? otherField = null;
        ChainComparison? op = null;
        JsonElement? value = null;
        ChainTolerance? tolerance = null;
        foreach (JsonProperty property in json.EnumerateObject())
        {
            string propertyPath = path + "." + property.Name;
            switch (property.Name)
            {
                case "field":
                    field = ReadString(property.Value, propertyPath);
                    break;
                case "otherField":
                    otherField = ReadString(property.Value, propertyPath);
                    break;
                case "op":
                    op = ReadString(property.Value, propertyPath) switch
                    {
                        "eq" => ChainComparison.Eq,
                        "ne" => ChainComparison.Ne,
                        "lt" => ChainComparison.Lt,
                        "le" => ChainComparison.Le,
                        "gt" => ChainComparison.Gt,
                        "ge" => ChainComparison.Ge,
                        "exists" => ChainComparison.Exists,
                        "missing" => ChainComparison.Missing,
                        _ => throw Invalid(propertyPath, "unknown operator.", "Use eq, ne, lt, le, gt, ge, exists or missing."),
                    };
                    break;
                case "value":
                    value = property.Value.Clone();
                    break;
                case "tolerance":
                    tolerance = ParseTolerance(property.Value, propertyPath);
                    break;
                default:
                    throw Unknown(propertyPath, "field, op, value, otherField, tolerance");
            }
        }

        if (op is null)
        {
            throw Invalid(path + ".op", "'op' is required.", "Use eq, ne, lt, le, gt, ge, exists or missing.");
        }

        return new ChainCondition(field, op.Value, value, otherField, tolerance);
    }

    private static ChainTolerance ParseTolerance(JsonElement json, string path)
    {
        RequireObject(json, path);
        decimal? absolute = null, relative = null;
        foreach (JsonProperty property in json.EnumerateObject())
        {
            string propertyPath = path + "." + property.Name;
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDecimal(out decimal number))
            {
                throw Invalid(propertyPath, "a tolerance must be a number.", "Pass for example {\"relative\": 0.02} or {\"absolute\": 0.01}.");
            }

            switch (property.Name)
            {
                case "absolute":
                    absolute = number;
                    break;
                case "relative":
                    relative = number;
                    break;
                default:
                    throw Unknown(propertyPath, "absolute, relative");
            }
        }

        return new ChainTolerance(absolute, relative);
    }

    private static string Indexed(string path, int index) =>
        path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";

    private static void RequireObject(JsonElement json, string path)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            throw Invalid(path, "expected a JSON object.", "See the description of read_chain for the shape of 'return'.");
        }
    }

    private static string ReadString(JsonElement json, string path) =>
        json.ValueKind == JsonValueKind.String
            ? json.GetString() ?? string.Empty
            : throw Invalid(path, "expected a string.", "Pass a field path or a reference as a JSON string.");

    private static bool ReadBoolean(JsonElement json, string path) =>
        json.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Invalid(path, "expected true or false.", "Pass a JSON boolean."),
        };

    private static JsonElement.ArrayEnumerator ReadArray(JsonElement json, string path) =>
        json.ValueKind == JsonValueKind.Array
            ? json.EnumerateArray()
            : throw Invalid(path, "expected an array.", "Pass a JSON array.");

    private static List<string> ReadStrings(JsonElement json, string path)
    {
        var values = new List<string>();
        int i = 0;
        foreach (JsonElement item in ReadArray(json, path))
        {
            values.Add(ReadString(item, Indexed(path, i++)));
        }

        return values;
    }

    private static BimproxyException Unknown(string path, string allowed) =>
        Invalid(path, "unknown property.", "Allowed properties: " + allowed + ".");
}
