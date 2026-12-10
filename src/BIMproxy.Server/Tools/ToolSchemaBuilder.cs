// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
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
using BIMproxy.Contracts.Tools.Geometry;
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
        TransformSchemaNode = TransformInputSchema,
    };

    /// <summary>The sentence that ends the listed description of a tool with describe-only arguments (the same for every tool).</summary>
    public const string MoreArgumentsSentence = "More arguments: describe_tool.";

    /// <summary>Builds the full input schema: every argument the server accepts (returned by <c>describe_tool</c>).</summary>
    public static JsonElement BuildInputSchema(ToolDescriptor descriptor) => BuildInputSchemas(descriptor).Full;

    /// <summary>
    /// Builds the full input schema and the listed one (<c>tools/list</c>). The listed schema leaves out the properties
    /// marked <see cref="DescribeOnlyAttribute"/>; when it leaves out at least one, its root is open, so a client that
    /// validates against it can still send an omitted argument. Nested objects stay closed.
    /// </summary>
    public static (JsonElement Full, JsonElement Listed, IReadOnlyList<string> Omitted) BuildInputSchemas(ToolDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        JsonTypeInfo typeInfo = ContractsJsonContext.Default.GetTypeInfo(descriptor.RequestType)
            ?? throw new InvalidOperationException($"Request type {descriptor.RequestType} of tool '{descriptor.Name}' is not registered in ContractsJsonContext.");

        // The lighter null convention applies to the core tools, the ones sent with every conversation.
        _dropOptionalNull = string.Equals(descriptor.Toolset, Toolsets.Core, StringComparison.Ordinal);
        JsonNode schema;
        try
        {
            schema = typeInfo.Options.GetJsonSchemaAsNode(descriptor.RequestType, ExporterOptions);
        }
        finally
        {
            _dropOptionalNull = false;
        }

        if (schema is JsonObject root)
        {
            root["additionalProperties"] = false;
        }

        JsonElement full = JsonSerializer.SerializeToElement(schema, ContractsJsonNodeContext.Default.JsonNode);
        var omitted = new List<string>();
        if (typeInfo.Kind == JsonTypeInfoKind.Object)
        {
            foreach (JsonPropertyInfo property in typeInfo.Properties)
            {
                if (property.AttributeProvider?.IsDefined(typeof(DescribeOnlyAttribute), inherit: true) == true)
                {
                    omitted.Add(property.Name);
                }
            }
        }

        if (omitted.Count == 0 || schema is not JsonObject fullRoot || fullRoot["properties"] is not JsonObject)
        {
            return (full, full, []);
        }

        var listedRoot = (JsonObject)fullRoot.DeepClone();
        var properties = (JsonObject)listedRoot["properties"]!;
        foreach (string name in omitted)
        {
            properties.Remove(name);
        }

        listedRoot.Remove("additionalProperties");
        return (full, JsonSerializer.SerializeToElement(listedRoot, ContractsJsonNodeContext.Default.JsonNode), omitted);
    }

    /// <summary>
    /// Builds the JSON schema of the <c>data</c> of a tool's response (ADR 0030 §4: returned by <c>describe_tool</c> on demand,
    /// so the AI writes valid <c>read_chain</c> paths). Model text and parameter values, written by converters, appear as
    /// strings (or numbers and objects for parameter values).
    /// </summary>
    public static JsonElement BuildOutputSchema(ToolDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.ResultType == typeof(JsonElement))
        {
            using JsonDocument any = JsonDocument.Parse("{\"description\":\"Depends on the call: the called tool's response (run_tool, run_write_tool) or the return clause (read_chain).\"}");
            return any.RootElement.Clone();
        }

        JsonTypeInfo typeInfo = ContractsJsonContext.Default.GetTypeInfo(descriptor.ResultType)
            ?? throw new InvalidOperationException($"Result type {descriptor.ResultType} of tool '{descriptor.Name}' is not registered in ContractsJsonContext.");

        JsonNode schema = typeInfo.Options.GetJsonSchemaAsNode(descriptor.ResultType, OutputExporterOptions);
        return JsonSerializer.SerializeToElement(schema, ContractsJsonNodeContext.Default.JsonNode);
    }

    private static readonly JsonSchemaExporterOptions OutputExporterOptions = new()
    {
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode = TransformOutputSchema,
    };

    private static JsonNode TransformOutputSchema(JsonSchemaExporterContext context, JsonNode schema)
    {
        if (Is(context, typeof(Contracts.Model.ModelText)))
        {
            schema = schema is JsonObject text ? text : new JsonObject();
            ((JsonObject)schema)["type"] = new JsonArray("string", "null");
        }
        else if (Is(context, typeof(Contracts.Model.ParameterData)))
        {
            schema = schema is JsonObject value ? value : new JsonObject();
            ((JsonObject)schema)["description"] = "Parameter value: string, integer, number, element reference object, or null.";
        }

        // The exporter does not call the transform for a nullable property whose type has a converter: patched from its object.
        if (schema is JsonObject owner
            && owner["properties"] is JsonObject properties
            && context.TypeInfo.Kind == JsonTypeInfoKind.Object)
        {
            foreach (JsonPropertyInfo property in context.TypeInfo.Properties)
            {
                Type declared = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                if (properties[property.Name] is JsonObject node && !node.ContainsKey("type"))
                {
                    if (declared == typeof(Contracts.Model.ModelText))
                    {
                        node["type"] = new JsonArray("string", "null");
                    }
                    else if (declared == typeof(Contracts.Model.ParameterData) && !node.ContainsKey("description"))
                    {
                        node["description"] = "Parameter value: string, integer, number, element reference object, or null.";
                    }
                }
            }
        }

        return TransformSchema(context, schema);
    }

    [ThreadStatic]
    private static int _shapeDepth;

    [ThreadStatic]
    private static bool _dropOptionalNull;

    // Every input property gets a type: an untyped schema ('true') lets a client send any JSON, and some clients then send
    // the value as a string. Raw JSON properties take their declared shape (SchemaShape) or, by default, a scalar.
    private static JsonNode TransformInputSchema(JsonSchemaExporterContext context, JsonNode schema)
    {
        schema = TransformSchema(context, schema);
        if (schema is not JsonObject owner
            || owner["properties"] is not JsonObject properties
            || context.TypeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return schema;
        }

        if (_dropOptionalNull)
        {
            DropNullFromOptionalTypes(owner, properties);
        }

        foreach (JsonPropertyInfo property in context.TypeInfo.Properties)
        {
            // The exporter leaves out the items of a list whose element has a converter: a list of plan point inputs is typed here.
            if (property.PropertyType.IsGenericType
                && property.PropertyType.GetGenericArguments() is [{ } element]
                && element == typeof(PlanPointInput)
                && properties[property.Name] is JsonObject list
                && !list.ContainsKey("items"))
            {
                list["items"] = PlanPointInputSchema();
                continue;
            }

            ICustomAttributeProvider? provider = property.AttributeProvider;
            SchemaShapeAttribute? shape = provider?
                .GetCustomAttributes(typeof(SchemaShapeAttribute), inherit: true)
                .OfType<SchemaShapeAttribute>()
                .FirstOrDefault();
            JsonObject? replacement;
            if (shape is not null)
            {
                replacement = ShapeSchema(context.TypeInfo.Options, shape.Shape);
            }
            else if ((Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) == typeof(JsonElement)
                && (properties[property.Name] is not JsonObject existing || !existing.ContainsKey("type")))
            {
                // A required value may be null (set_parameters clears an element id with it); an optional one is omitted
                // instead. A shape matches its parser exactly. Type only, no description: tools/list has a size budget, and
                // the tool and parent descriptions say what the value means.
                properties[property.Name] = ScalarSchema(nullable: _shapeDepth == 0 && property.PropertyType == typeof(JsonElement));
                continue;
            }
            else
            {
                continue;
            }

            DescriptionAttribute? description = provider?
                .GetCustomAttributes(typeof(DescriptionAttribute), inherit: true)
                .OfType<DescriptionAttribute>()
                .FirstOrDefault();
            if (description is not null)
            {
                replacement.Remove("description");
                replacement.Insert(0, "description", description.Description);
            }

            properties[property.Name] = replacement;
        }

        return schema;
    }

    // An optional argument is left out instead of being null: "type": ["string", "null"] says nothing more than "string" (the
    // server still accepts an explicit null, it is only no longer advertised). A required value keeps its union: null may mean
    // something (set_parameters clears an element id with it).
    private static void DropNullFromOptionalTypes(JsonObject owner, JsonObject properties)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (owner["required"] is JsonArray requiredNames)
        {
            foreach (JsonNode? name in requiredNames)
            {
                if (name?.GetValue<string>() is { } text)
                {
                    required.Add(text);
                }
            }
        }

        foreach (KeyValuePair<string, JsonNode?> entry in properties)
        {
            if (required.Contains(entry.Key) || entry.Value is not JsonObject node || node["type"] is not JsonArray types)
            {
                continue;
            }

            var kept = types.Select(t => t?.GetValue<string>()).Where(t => t is not null and not "null").ToList();
            if (kept.Count == types.Count || kept.Count == 0)
            {
                continue;
            }

            node["type"] = kept.Count == 1 ? JsonValue.Create(kept[0]) : new JsonArray(kept.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
        }
    }

    // The shape is a contract record parsed by the server itself, which refuses unknown members at every level.
    private static JsonObject ShapeSchema(JsonSerializerOptions options, Type shape)
    {
        JsonNode node;
        _shapeDepth++;
        try
        {
            node = options.GetJsonSchemaAsNode(shape, ExporterOptions);
        }
        finally
        {
            _shapeDepth--;
        }

        if (node is not JsonObject root)
        {
            throw new InvalidOperationException($"Schema shape {shape} is not a JSON object.");
        }

        CloseObjects(root);
        return root;
    }

    private static void CloseObjects(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj["properties"] is JsonObject)
            {
                obj["additionalProperties"] = false;
            }

            foreach (KeyValuePair<string, JsonNode?> child in obj.ToList())
            {
                CloseObjects(child.Value);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? item in array)
            {
                CloseObjects(item);
            }
        }
    }

    private static JsonObject ScalarSchema(bool nullable) => new()
    {
        ["type"] = nullable ? new JsonArray("string", "number", "boolean", "null") : new JsonArray("string", "number", "boolean"),
    };

    // Converters hide the shape of these types: the declared type of the property is checked as well as the type itself.
    private static bool Is(JsonSchemaExporterContext context, Type type)
    {
        Type own = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;
        Type? declared = context.PropertyInfo?.PropertyType;
        return own == type || (declared is not null && (Nullable.GetUnderlyingType(declared) ?? declared) == type);
    }

    private static JsonNode TransformSchema(JsonSchemaExporterContext context, JsonNode schema)
    {
        // Points use a custom converter ([x, y], ADR 0025): the exporter cannot see their shape, so it is written here.
        if (context.TypeInfo.Type == typeof(PlanPoint) || context.TypeInfo.Type == typeof(SheetPoint))
        {
            schema = PointSchema(context.PropertyInfo is { IsSetNullable: true });
        }

        // A plan point input is [x, y] or a reference object (ADR 0033): the forms are in the field description, not in the schema.
        if (context.TypeInfo.Type == typeof(PlanPointInput))
        {
            schema = PlanPointInputSchema();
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

    private static JsonObject PlanPointInputSchema() => new()
    {
        ["anyOf"] = new JsonArray(PointSchema(nullable: false), new JsonObject { ["type"] = "object" }),
    };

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
