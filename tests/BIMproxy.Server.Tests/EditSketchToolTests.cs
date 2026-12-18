// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>Schema, size and placement of <c>edit_sketch</c> in the catalog.</summary>
public sealed class EditSketchToolTests
{
    private const int NewToolCeiling = 6000;

    [Fact]
    public void Input_schema_is_strict_and_described_and_needs_only_the_id()
    {
        Tool tool = new McpToolCatalog().Tools.Single(t => t.Name == "edit_sketch");
        JsonElement schema = tool.InputSchema;

        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Equal("id");
        JsonElement properties = schema.GetProperty("properties");
        foreach (string name in new[] { "id", "outline", "arcs", "holes", "edges", "profile" })
        {
            properties.TryGetProperty(name, out JsonElement property).Should().BeTrue(name);
            property.TryGetProperty("description", out _).Should().BeTrue(name + " needs a description for the AI");
        }
    }

    [Fact]
    public void Definition_stays_under_the_ceiling_of_a_new_tool()
    {
        var catalog = new McpToolCatalog();
        Tool tool = catalog.Tools.Single(t => t.Name == "edit_sketch");
        catalog.TryGet("edit_sketch", out ToolDescriptor descriptor).Should().BeTrue();

        int size = descriptor.Description.Length + JsonSerializer.Serialize(tool.InputSchema).Length;

        size.Should().BeLessThanOrEqualTo(NewToolCeiling);
    }

    [Fact]
    public void Tool_is_optional_so_the_core_list_does_not_grow()
    {
        var catalog = new McpToolCatalog();
        catalog.TryGet("edit_sketch", out ToolDescriptor descriptor).Should().BeTrue();

        descriptor.Toolset.Should().Be(Toolsets.Architecture);
        descriptor.Toolset.Should().NotBe(Toolsets.Core);
        descriptor.Risk.Should().Be(RiskLevel.Write);
    }
}
