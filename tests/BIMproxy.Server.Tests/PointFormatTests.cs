// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests;

/// <summary>ADR 0025: a 2D point is written [x, y] in every tool; the object form is still read.</summary>
public sealed class PointFormatTests
{
    [Fact]
    public void No_tool_input_schema_asks_for_an_x_y_object()
    {
        var offenders = new List<string>();
        foreach (ToolDescriptor descriptor in ToolCatalog.All)
        {
            Visit(ToolSchemaBuilder.BuildInputSchema(descriptor), descriptor.Name, offenders);
        }

        offenders.Should().BeEmpty("points are [x, y] arrays in every tool");
    }

    [Fact]
    public void No_listed_input_schema_asks_for_an_x_y_object()
    {
        var offenders = new List<string>();
        foreach (ModelContextProtocol.Protocol.Tool tool in new McpToolCatalog().GetListedTools())
        {
            Visit(tool.InputSchema, tool.Name, offenders);
        }

        offenders.Should().BeEmpty("points are [x, y] arrays in the listed schemas too");
    }

    [Fact]
    public void Point_properties_are_two_number_arrays_with_their_description()
    {
        JsonElement schema = ToolSchemaBuilder.BuildInputSchema(ToolCatalog.All.Single(d => d.Name == "create_text_note"));
        JsonElement position = schema.GetProperty("properties").GetProperty("position");

        position.GetProperty("type").GetString().Should().Be("array");
        position.GetProperty("minItems").GetInt32().Should().Be(2);
        position.GetProperty("maxItems").GetInt32().Should().Be(2);
        position.GetProperty("description").GetString().Should().Contain("[x, y]");
        schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Should().Contain("position");

        JsonElement optional = ToolSchemaBuilder.BuildInputSchema(ToolCatalog.All.Single(d => d.Name == "create_room"))
            .GetProperty("properties").GetProperty("point");
        optional.GetProperty("anyOf").EnumerateArray().Select(t => t.GetProperty("type").GetString()).Should().Equal("array", "object");
    }

    [Theory]
    [InlineData("[1.5, -2]")]
    [InlineData("{\"x\": 1.5, \"y\": -2}")]
    [InlineData("{\"X\": 1.5, \"Y\": -2}")]
    public void Both_forms_are_read_and_the_array_is_written(string json)
    {
        PlanPoint point = JsonSerializer.Deserialize(json, ContractsJsonContext.Default.PlanPoint)!;

        point.Should().Be(new PlanPoint(1.5, -2));
        JsonSerializer.Serialize(point, ContractsJsonContext.Default.PlanPoint).Should().Be("[1.5,-2]");
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("[1, 2, 3]")]
    [InlineData("{\"x\": 1}")]
    [InlineData("{\"x\": 1, \"y\": 2, \"z\": 3}")]
    [InlineData("\"1,2\"")]
    public void Malformed_points_are_refused(string json)
    {
        FluentActions.Invoking(() => JsonSerializer.Deserialize(json, ContractsJsonContext.Default.PlanPoint)).Should().Throw<JsonException>();
    }

    private static void Visit(JsonElement node, string path, List<string> offenders)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in node.EnumerateArray())
            {
                Visit(item, path, offenders);
            }

            return;
        }

        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (node.TryGetProperty("properties", out JsonElement properties) && properties.ValueKind == JsonValueKind.Object)
        {
            string[] names = properties.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
            if (names.SequenceEqual(["x", "y"]))
            {
                offenders.Add(path);
            }
        }

        foreach (JsonProperty property in node.EnumerateObject())
        {
            Visit(property.Value, path + "." + property.Name, offenders);
        }
    }
}
