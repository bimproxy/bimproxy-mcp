// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Chains;

/// <summary>Builds the rows of a planned <c>return</c> clause: the base rows, joined, then filtered by its conditions.</summary>
internal static class ChainReturnRows
{
    private const decimal MaxExactOperand = 1_000_000_000_000_000_000m;

    public static List<ChainReturnRow> Select(ChainReturnPlan plan, ChainReturnCounters counters)
    {
        List<ChainReturnRow> rows = plan.Base.Rows.Select(r => new ChainReturnRow(r, plan.Joins.Count)).ToList();
        for (int j = 0; j < plan.Joins.Count; j++)
        {
            rows = ApplyJoin(rows, j, plan.Joins[j], counters);
        }

        return rows.Where(row => Matches(row, plan.Conditions, counters)).ToList();
    }

    public static BimproxyException TooManyRows(string path) =>
        new(
            ErrorCodes.LimitExceeded,
            string.Format(
                CultureInfo.InvariantCulture,
                "The rows at '{0}' exceed the limit of {1} items per step.",
                path,
                BimproxyLimits.MaxChainItemsPerStep),
            "Narrow the steps (filters, category, level) so that each step handles at most this many items.",
            ErrorDetails.Technical(("path", path)));

    private static List<ChainReturnRow> ApplyJoin(List<ChainReturnRow> rows, int joinIndex, ChainJoinPlan join, ChainReturnCounters counters)
    {
        var index = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        foreach (JsonElement candidate in join.Source.Rows)
        {
            if (!ChainReturnRow.TryGet(candidate, join.EqualsField.Segments, out JsonElement key) || key.ValueKind == JsonValueKind.Null)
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

        var output = new List<ChainReturnRow>();
        foreach (ChainReturnRow row in rows)
        {
            List<JsonElement>? matches = null;
            if (row.TryGet(join.On, out JsonElement key) && key.ValueKind != JsonValueKind.Null)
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

    private static void Add(List<ChainReturnRow> rows, ChainReturnRow row)
    {
        if (rows.Count >= BimproxyLimits.MaxChainItemsPerStep)
        {
            throw TooManyRows("return.join");
        }

        rows.Add(row);
    }

    private static bool Matches(ChainReturnRow row, List<ChainConditionPlan> conditions, ChainReturnCounters counters)
    {
        foreach (ChainConditionPlan condition in conditions)
        {
            bool found = row.TryGet(condition.Field, out JsonElement left);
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
                : row.TryGet(condition.Other, out right);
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

    private static bool? Compare(JsonElement left, JsonElement right, ChainComparison op, ChainResolvedTolerance? tolerance)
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

    private static bool CompareNumbers(ChainNumber a, ChainNumber b, ChainComparison op, ChainResolvedTolerance? tolerance)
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
}
