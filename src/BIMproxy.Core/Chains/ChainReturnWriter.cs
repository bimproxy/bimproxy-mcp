// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Core.Chains;

/// <summary>Writes the rows, groups or totals of a <c>return</c> clause, with the model fields they copy.</summary>
internal static class ChainReturnWriter
{
    public static ChainReturnResult Write(ChainReturnPlan plan, List<ChainReturnRow> rows, ChainReturnCounters counters)
    {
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

    public static void WriteNumberMirror(Utf8JsonWriter writer, string name, List<ChainReturnField> fields, Func<ChainReturnField, JsonElement?> valueOf)
    {
        if (fields.Count == 0)
        {
            return;
        }

        writer.WritePropertyName(name);
        WriteMirrorLevel(writer, fields, 0, valueOf);
    }

    private static void WriteRows(Utf8JsonWriter writer, ChainReturnPlan plan, List<ChainReturnRow> rows, ChainReturnCounters counters, List<ModelField> modelFields)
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
            ChainReturnRow row = rows[i];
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
            ChainJoinPlan join = plan.Joins[j];
            foreach (ChainFieldClasses.NestedField field in join.Source.Classes.FieldsUnder(join.Source.Prefix))
            {
                modelFields.Add(new ModelField(Append("rows[]." + join.Alias, field.Suffix), field.Class));
            }
        }
    }

    private static void WriteGroups(Utf8JsonWriter writer, ChainReturnPlan plan, List<ChainReturnRow> rows, ChainReturnCounters counters, List<ModelField> modelFields)
    {
        var groups = new List<ChainReturnGroup>();
        var byKey = new Dictionary<string, ChainReturnGroup>(StringComparer.Ordinal);
        var keyBuilder = new StringBuilder();
        foreach (ChainReturnRow row in rows)
        {
            keyBuilder.Clear();
            bool comparable = true;
            foreach (ChainReturnField field in plan.GroupBy)
            {
                string component = "null";
                if (row.TryGet(field, out JsonElement value) && value.ValueKind != JsonValueKind.Null)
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
            if (!byKey.TryGetValue(groupKey, out ChainReturnGroup? group))
            {
                group = new ChainReturnGroup(row, plan);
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
            ChainReturnGroup group = groups[i];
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

    private static void WriteTotals(Utf8JsonWriter writer, ChainReturnPlan plan, List<ChainReturnRow> rows, ChainReturnCounters counters)
    {
        ChainReturnGroup? total = null;
        foreach (ChainReturnRow row in rows)
        {
            total ??= new ChainReturnGroup(row, plan);
            total.Add(row, plan, counters);
        }

        writer.WriteStartObject();
        (total ?? ChainReturnGroup.Empty(plan)).WriteAggregates(writer, plan);
        writer.WriteNumber("incomparable", counters.Incomparable);
        writer.WriteNumber("skippedValues", counters.SkippedValues);
        writer.WriteEndObject();
    }

    private static void WriteMirror(Utf8JsonWriter writer, ChainReturnRow row, List<ChainReturnField> fields) =>
        WriteMirrorLevel(writer, fields, 0, field => row.TryGet(field, out JsonElement value) ? value : null);

    private static void WriteMirrorLevel(Utf8JsonWriter writer, IEnumerable<ChainReturnField> fields, int depth, Func<ChainReturnField, JsonElement?> valueOf)
    {
        writer.WriteStartObject();
        foreach (IGrouping<string, ChainReturnField> member in fields.GroupBy(f => f.Mirror[depth], StringComparer.Ordinal))
        {
            writer.WritePropertyName(member.Key);
            ChainReturnField first = member.First();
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

    private static void AddMirrorFields(List<ModelField> modelFields, string prefix, List<ChainReturnField> fields)
    {
        foreach (ChainReturnField field in fields)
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
}
