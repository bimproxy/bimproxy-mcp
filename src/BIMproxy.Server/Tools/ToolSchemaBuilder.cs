// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Sheets;

namespace BIMproxy.Server.Tools;

/// <summary>
/// Builds the strict JSON input schema of a tool from its request type (source-generated metadata, no reflection
/// on values). Property descriptions come from <see cref="DescriptionAttribute"/>; unknown properties are rejected.
/// </summary>
internal static class ToolSchemaBuilder
{
    private static readonly JsonSchemaExporterOptions ExporterOptions = new()
    {
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode = TransformSchema,
    };

    public static JsonElement BuildInputSchema(ToolDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        JsonTypeInfo typeInfo = ContractsJsonContext.Default.GetTypeInfo(descriptor.RequestType)
            ?? throw new InvalidOperationException($"Request type {descriptor.RequestType} of tool '{descriptor.Name}' is not registered in ContractsJsonContext.");

        JsonNode schema = typeInfo.Options.GetJsonSchemaAsNode(descriptor.RequestType, ExporterOptions);
        if (schema is JsonObject root)
        {
            root["additionalProperties"] = false;
        }

        return JsonSerializer.SerializeToElement(schema, ContractsJsonNodeContext.Default.JsonNode);
    }

    private static JsonNode TransformSchema(JsonSchemaExporterContext context, JsonNode schema)
    {
        // Points use a custom converter ([x, y], ADR 0025): the exporter cannot see their shape, so it is written here.
        if (context.TypeInfo.Type == typeof(PlanPoint) || context.TypeInfo.Type == typeof(SheetPoint))
        {
            schema = PointSchema(context.PropertyInfo is { IsSetNullable: true });
        }

        if (schema is not JsonObject node)
        {
            return schema;
        }

        ICustomAttributeProvider? provider = context.PropertyInfo?.AttributeProvider ?? context.TypeInfo.Type;
        if (provider is null)
        {
            return schema;
        }

        DescriptionAttribute? description = provider
            .GetCustomAttributes(typeof(DescriptionAttribute), inherit: true)
            .OfType<DescriptionAttribute>()
            .FirstOrDefault();

        if (description is not null && !node.ContainsKey("description"))
        {
            node.Insert(0, "description", description.Description);
        }

        AllowedStringValuesAttribute? allowed = provider
            .GetCustomAttributes(typeof(AllowedStringValuesAttribute), inherit: true)
            .OfType<AllowedStringValuesAttribute>()
            .FirstOrDefault();

        if (allowed is not null && !node.ContainsKey("enum"))
        {
            var values = new JsonArray();
            foreach (string value in allowed.Values)
            {
                values.Add(value);
            }

            node["enum"] = values;
        }

        // Bounds stated in the property attributes (the same numbers as the description) are real schema constraints.
        if (context.PropertyInfo is not null)
        {
            ValueRangeAttribute? range = provider.GetCustomAttributes(typeof(ValueRangeAttribute), inherit: true).OfType<ValueRangeAttribute>().FirstOrDefault();
            if (range is not null)
            {
                node["minimum"] = range.Minimum;
                node["maximum"] = range.Maximum;
            }

            ItemCountAttribute? items = provider.GetCustomAttributes(typeof(ItemCountAttribute), inherit: true).OfType<ItemCountAttribute>().FirstOrDefault();
            if (items is not null)
            {
                node["minItems"] = items.Minimum;
                node["maxItems"] = items.Maximum;
            }
        }

        return schema;
    }

    private static JsonObject PointSchema(bool nullable) => new()
    {
        ["type"] = nullable ? new JsonArray("array", "null") : "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = 2,
        ["maxItems"] = 2,
    };
}

/// <summary>Source-generated metadata for <see cref="JsonNode"/> serialization in the server.</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class ContractsJsonNodeContext : System.Text.Json.Serialization.JsonSerializerContext;
