// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>Schema, size and placement of the two curtain wall tools in the catalog.</summary>
public sealed class CurtainWallToolTests
{
    private const int NewToolCeiling = 6000;

    [Theory]
    [InlineData("get_curtain_grid")]
    [InlineData("manage_curtain_wall")]
    public void Each_tool_stays_under_the_ceiling_of_a_new_tool_and_out_of_the_core_list(string name)
    {
        var catalog = new McpToolCatalog();
        Tool tool = catalog.Tools.Single(t => t.Name == name);
        catalog.TryGet(name, out ToolDescriptor descriptor).Should().BeTrue();

        int size = descriptor.Description.Length + JsonSerializer.Serialize(tool.InputSchema).Length;

        size.Should().BeLessThanOrEqualTo(NewToolCeiling);
        descriptor.Toolset.Should().Be(Toolsets.Architecture);
        descriptor.Toolset.Should().NotBe(Toolsets.Core);
    }

    [Fact]
    public void The_read_schema_bounds_the_ids_and_describes_every_property()
    {
        JsonElement schema = new McpToolCatalog().Tools.Single(t => t.Name == "get_curtain_grid").InputSchema;

        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Contain("ids");
        JsonElement properties = schema.GetProperty("properties");
        foreach (JsonProperty property in properties.EnumerateObject())
        {
            property.Value.TryGetProperty("description", out _).Should().BeTrue(property.Name + " needs a description for the AI");
        }

        properties.GetProperty("ids").GetProperty("minItems").GetInt32().Should().Be(1);
        properties.GetProperty("ids").GetProperty("maxItems").GetInt32().Should().Be(20);
    }

    [Fact]
    public void The_write_schema_requires_the_wall_and_the_operations_and_bounds_them()
    {
        JsonElement schema = new McpToolCatalog().Tools.Single(t => t.Name == "manage_curtain_wall").InputSchema;

        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Contain(["id", "operations"]);
        JsonElement operations = schema.GetProperty("properties").GetProperty("operations");
        operations.GetProperty("minItems").GetInt32().Should().Be(1);
        operations.GetProperty("maxItems").GetInt32().Should().Be(200);
        operations.GetProperty("items").GetProperty("properties").GetProperty("op").GetProperty("enum").EnumerateArray()
            .Select(e => e.GetString()).Should().Contain(["set_layout", "add_grid_lines", "remove_grid_lines", "set_panels", "set_mullions", "remove_mullions"]);
    }
}
