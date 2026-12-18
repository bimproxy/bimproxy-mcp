// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace BIMproxy.Core.Chains;

/// <summary>The rows sharing one group key (or all rows, for totals), with their running aggregates.</summary>
internal sealed class ChainReturnGroup
{
    private readonly ChainSumAccumulator[] _sums;
    private readonly JsonElement?[] _mins;
    private readonly JsonElement?[] _maxs;
    private int _count;

    public ChainReturnGroup(ChainReturnRow first, ChainReturnPlan plan)
    {
        First = first;
        _sums = plan.Sum.Select(_ => new ChainSumAccumulator()).ToArray();
        _mins = new JsonElement?[plan.Min.Count];
        _maxs = new JsonElement?[plan.Max.Count];
    }

    public ChainReturnRow First { get; }

    public static ChainReturnGroup Empty(ChainReturnPlan plan) => new(new ChainReturnRow(default, plan.Joins.Count), plan);

    public void Add(ChainReturnRow row, ChainReturnPlan plan, ChainReturnCounters counters)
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

    public void WriteAggregates(Utf8JsonWriter writer, ChainReturnPlan plan)
    {
        if (plan.Count)
        {
            writer.WriteNumber("count", _count);
        }

        ChainReturnWriter.WriteNumberMirror(writer, "sum", plan.Sum, field => _sums[plan.Sum.IndexOf(field)].ToJson());
        ChainReturnWriter.WriteNumberMirror(writer, "min", plan.Min, field => _mins[plan.Min.IndexOf(field)]);
        ChainReturnWriter.WriteNumberMirror(writer, "max", plan.Max, field => _maxs[plan.Max.IndexOf(field)]);
    }

    private static void Extreme(ChainReturnRow row, List<ChainReturnField> fields, JsonElement?[] current, ChainReturnCounters counters, bool keepLower)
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

    private static bool TryNumber(ChainReturnRow row, ChainReturnField field, ChainReturnCounters counters, out JsonElement value)
    {
        if (row.TryGet(field, out value) && value.ValueKind == JsonValueKind.Number)
        {
            return true;
        }

        counters.SkippedValues++;
        return false;
    }
}
