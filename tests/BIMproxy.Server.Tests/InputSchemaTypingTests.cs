// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Every property of every tool's input schema is typed. An untyped property (schema <c>true</c>) lets a client send any
/// JSON, and real clients then send structured values as strings, which the server refuses (read_chain 'return', lot C).
/// </summary>
public sealed class InputSchemaTypingTests
{
    [Fact]
    public void Every_property_of_every_input_schema_has_a_type()
    {
        var offenders = new List<string>();
        foreach (ToolDescriptor descriptor in ToolCatalog.All)
        {
            JsonElement root = ToolSchemaBuilder.BuildInputSchema(descriptor);
            Visit(root, root, descriptor.Name, offenders);
        }

        offenders.Should().BeEmpty("a client must know the JSON type of every argument; untyped: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Every_property_of_every_listed_input_schema_has_a_type()
    {
        var offenders = new List<string>();
        foreach (ModelContextProtocol.Protocol.Tool tool in new McpToolCatalog().GetListedTools())
        {
            Visit(tool.InputSchema, tool.InputSchema, tool.Name, offenders);
        }

        offenders.Should().BeEmpty("the listed schema of a core tool is typed like the full one; untyped: " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_read_chain_return_clause_is_a_closed_object()
    {
        JsonElement schema = ToolSchemaBuilder.BuildInputSchema(ToolCatalog.All.Single(d => d.Name == "read_chain"));
        JsonElement clause = schema.GetProperty("properties").GetProperty("return");

        clause.GetProperty("type").GetString().Should().Be("object");
        clause.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        clause.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Equal("from");
        clause.GetProperty("properties").EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(["from", "join", "where", "groupBy", "count", "sum", "min", "max", "select", "limit"]);
        clause.GetProperty("properties").GetProperty("count").GetProperty("type").GetString().Should().Be("boolean");
        clause.GetProperty("properties").GetProperty("limit").GetProperty("type").GetString().Should().Be("integer");

        JsonElement join = clause.GetProperty("properties").GetProperty("join").GetProperty("items");
        join.GetProperty("properties").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["from", "on", "equals", "as", "kind"]);
        join.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();

        JsonElement where = clause.GetProperty("properties").GetProperty("where").GetProperty("items");
        where.GetProperty("properties").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["field", "op", "value", "otherField", "tolerance"]);
        where.GetProperty("properties").GetProperty("op").GetProperty("enum").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("eq", "ne", "lt", "le", "gt", "ge", "exists", "missing");
        where.GetProperty("properties").GetProperty("value").GetProperty("type").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("string", "number", "boolean");

        JsonElement step = schema.GetProperty("properties").GetProperty("steps").GetProperty("items");
        step.GetProperty("type").GetString().Should().Be("object");
        step.GetProperty("properties").GetProperty("arguments").GetProperty("type").GetString().Should().Be("object");
    }

    private static void Visit(JsonElement schema, JsonElement root, string path, List<string> offenders)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("properties", out JsonElement properties))
        {
            foreach (JsonProperty property in properties.EnumerateObject())
            {
                string child = path + "." + property.Name;
                if (!IsTyped(property.Value, root, depth: 0))
                {
                    offenders.Add(child);
                }

                Visit(property.Value, root, child, offenders);
            }
        }

        if (schema.TryGetProperty("items", out JsonElement items))
        {
            if (!IsTyped(items, root, depth: 0))
            {
                offenders.Add(path + "[]");
            }

            Visit(items, root, path + "[]", offenders);
        }

        if (schema.TryGetProperty("additionalProperties", out JsonElement additional) && additional.ValueKind == JsonValueKind.Object)
        {
            if (!IsTyped(additional, root, depth: 0))
            {
                offenders.Add(path + ".*");
            }

            Visit(additional, root, path + ".*", offenders);
        }

        foreach (string keyword in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (schema.TryGetProperty(keyword, out JsonElement members))
            {
                int i = 0;
                foreach (JsonElement member in members.EnumerateArray())
                {
                    Visit(member, root, path + "." + keyword + "[" + i++ + "]", offenders);
                }
            }
        }

        if (schema.TryGetProperty("$defs", out JsonElement definitions))
        {
            foreach (JsonProperty definition in definitions.EnumerateObject())
            {
                Visit(definition.Value, root, "#/$defs/" + definition.Name, offenders);
            }
        }
    }

    // Typed: a 'type', a '$ref' to a typed schema, or an 'anyOf'/'oneOf' whose members are all typed.
    private static bool IsTyped(JsonElement schema, JsonElement root, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > 32)
        {
            return false;
        }

        if (schema.TryGetProperty("type", out _))
        {
            return true;
        }

        if (schema.TryGetProperty("$ref", out JsonElement reference))
        {
            return Resolve(root, reference.GetString()) is JsonElement target && IsTyped(target, root, depth + 1);
        }

        foreach (string keyword in new[] { "anyOf", "oneOf" })
        {
            if (schema.TryGetProperty(keyword, out JsonElement members))
            {
                return members.GetArrayLength() > 0 && members.EnumerateArray().All(m => IsTyped(m, root, depth + 1));
            }
        }

        return false;
    }

    private static JsonElement? Resolve(JsonElement root, string? pointer)
    {
        if (pointer is null || !pointer.StartsWith('#'))
        {
            return null;
        }

        JsonElement current = root;
        foreach (string token in pointer[1..].Split('/', System.StringSplitOptions.RemoveEmptyEntries))
        {
            string name = token.Replace("~1", "/", System.StringComparison.Ordinal).Replace("~0", "~", System.StringComparison.Ordinal);
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(name, out JsonElement next))
            {
                current = next;
            }
            else if (current.ValueKind == JsonValueKind.Array && int.TryParse(name, out int index) && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }
}
