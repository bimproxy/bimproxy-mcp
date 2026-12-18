// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>Schema, size and placement of <c>get_sketch</c> in the catalog.</summary>
public sealed class GetSketchToolTests
{
    private const int NewToolCeiling = 6000;

    [Fact]
    public void Input_schema_is_strict_bounded_and_described()
    {
        Tool tool = new McpToolCatalog().Tools.Single(t => t.Name == "get_sketch");
        JsonElement schema = tool.InputSchema;

        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Contain("ids");
        JsonElement properties = schema.GetProperty("properties");
        foreach (JsonProperty property in properties.EnumerateObject())
        {
            property.Value.TryGetProperty("description", out _).Should().BeTrue(property.Name + " needs a description for the AI");
        }

        JsonElement ids = properties.GetProperty("ids");
        ids.GetProperty("minItems").GetInt32().Should().Be(1);
        ids.GetProperty("maxItems").GetInt32().Should().Be(20);
        properties.GetProperty("frame").GetProperty("enum").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("project", "internal", "shared");
    }

    [Fact]
    public void Definition_stays_under_the_ceiling_of_a_new_tool()
    {
        var catalog = new McpToolCatalog();
        Tool tool = catalog.Tools.Single(t => t.Name == "get_sketch");
        catalog.TryGet("get_sketch", out ToolDescriptor descriptor).Should().BeTrue();

        int size = descriptor.Description.Length + JsonSerializer.Serialize(tool.InputSchema).Length;

        size.Should().BeLessThanOrEqualTo(NewToolCeiling);
    }

    [Fact]
    public void Tool_is_optional_so_the_core_list_does_not_grow()
    {
        var catalog = new McpToolCatalog();
        catalog.TryGet("get_sketch", out ToolDescriptor descriptor).Should().BeTrue();

        descriptor.Toolset.Should().Be(Toolsets.Elements);
        descriptor.Toolset.Should().NotBe(Toolsets.Core);
        descriptor.Risk.Should().Be(RiskLevel.Read);
    }
}
