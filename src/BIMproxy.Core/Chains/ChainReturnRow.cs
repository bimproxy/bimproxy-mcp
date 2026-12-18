// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json;
using BIMproxy.Core.References;

namespace BIMproxy.Core.Chains;

/// <summary>A base row with the row matched by each join, or null where a join matched none.</summary>
internal sealed class ChainReturnRow
{
    public ChainReturnRow(JsonElement baseRow, int joinCount)
    {
        Base = baseRow;
        Joined = new JsonElement?[joinCount];
    }

    private ChainReturnRow(JsonElement baseRow, JsonElement?[] joined)
    {
        Base = baseRow;
        Joined = joined;
    }

    public JsonElement Base { get; }

    public JsonElement?[] Joined { get; }

    public ChainReturnRow With(int joinIndex, JsonElement joined)
    {
        var copy = (JsonElement?[])Joined.Clone();
        copy[joinIndex] = joined;
        return new ChainReturnRow(Base, copy);
    }

    public bool TryGet(ChainReturnField field, out JsonElement value)
    {
        if (field.SourceIndex == 0)
        {
            return TryGet(Base, field.Segments, out value);
        }

        if (Joined[field.SourceIndex - 1] is { } joined)
        {
            return TryGet(joined, field.Segments, out value);
        }

        value = default;
        return false;
    }

    public static bool TryGet(JsonElement root, IReadOnlyList<ReferenceSegment> segments, out JsonElement value)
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
}
