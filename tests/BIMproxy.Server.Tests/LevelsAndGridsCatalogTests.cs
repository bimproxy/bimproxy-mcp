// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Grids;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

public sealed class LevelsAndGridsCatalogTests
{
    [Theory]
    [InlineData(CreateLevelTool.Name, false, new[] { "name", "elevation" })]
    [InlineData(ModifyLevelTool.Name, false, new[] { "id" })]
    [InlineData(DeleteLevelTool.Name, true, new[] { "id" })]
    [InlineData(CreateGridTool.Name, false, new[] { "name" })]
    public void Levels_and_grids_write_tools_have_strict_described_schemas_and_the_right_toolset(
        string toolName,
        bool expectedDestructive,
        string[] expectedRequired)
    {
        var catalog = new McpToolCatalog();
        ToolDescriptor descriptor = catalog.Descriptors.Single(d => d.Name == toolName);
        Tool tool = catalog.Tools.Single(t => t.Name == toolName);

        descriptor.Toolset.Should().Be(toolName == CreateLevelTool.Name ? Toolsets.Core : Toolsets.Architecture);
        tool.Annotations!.ReadOnlyHint.Should().BeFalse();
        tool.Annotations.DestructiveHint.Should().Be(expectedDestructive);
        tool.Annotations.OpenWorldHint.Should().BeFalse();

        JsonElement schema = tool.InputSchema;
        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();

        string[] required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToArray();
        required.Should().BeEquivalentTo(expectedRequired);

        foreach (JsonProperty property in schema.GetProperty("properties").EnumerateObject())
        {
            property.Value.TryGetProperty("description", out _).Should().BeTrue(property.Name + " needs a description");
        }
    }
}
