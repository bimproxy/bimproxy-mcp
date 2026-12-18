// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>Schema, toolset and annotation checks for the view write tools.</summary>
public sealed class ViewsWriteSchemaTests
{
    [Fact]
    public void View_write_tools_are_in_the_views_toolset_with_strict_schemas_enums_and_write_annotations()
    {
        var catalog = new McpToolCatalog();
        string[] expectedNames = [CreateViewTool.Name, RenameViewTool.Name, DuplicateViewTool.Name, ApplyViewTemplateTool.Name];

        foreach (string name in expectedNames)
        {
            catalog.TryGet(name, out ToolDescriptor descriptor).Should().BeTrue();
            descriptor.Toolset.Should().Be(Toolsets.Views);
            descriptor.Risk.Should().Be(RiskLevel.Write);
            descriptor.Annotations.ReadOnly.Should().BeFalse();
            descriptor.Annotations.Destructive.Should().BeFalse();
            descriptor.Annotations.OpenWorld.Should().BeFalse();

            Tool tool = catalog.Tools.Single(t => t.Name == name);
            JsonElement schema = tool.InputSchema;
            schema.GetProperty("type").GetString().Should().Be("object");
            schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
            foreach (JsonProperty prop in schema.GetProperty("properties").EnumerateObject())
            {
                prop.Value.TryGetProperty("description", out _).Should().BeTrue(name + "." + prop.Name + " must have a description");
            }
        }

        Tool createView = catalog.Tools.Single(t => t.Name == CreateViewTool.Name);
        createView.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(["kind", "name"]);
        createView.InputSchema.GetProperty("properties").GetProperty("kind").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString())
            .Should().Equal(CreateViewKinds.All);
        createView.InputSchema.GetProperty("properties").GetProperty("viewFamilyTypeId").GetProperty("type")
            .EnumerateArray().Select(e => e.GetString())
            .Should().Contain("null").And.Contain("integer");

        Tool duplicateView = catalog.Tools.Single(t => t.Name == DuplicateViewTool.Name);
        duplicateView.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("viewId");
        duplicateView.InputSchema.GetProperty("properties").GetProperty("mode").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString())
            .Should().Equal(DuplicateViewModes.Duplicate, DuplicateViewModes.WithDetailing, DuplicateViewModes.AsDependent);

        Tool renameView = catalog.Tools.Single(t => t.Name == RenameViewTool.Name);
        renameView.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(["viewId", "name"]);

        Tool applyTemplate = catalog.Tools.Single(t => t.Name == ApplyViewTemplateTool.Name);
        applyTemplate.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("viewId");
        applyTemplate.InputSchema.GetProperty("properties").GetProperty("templateId").GetProperty("type")
            .EnumerateArray().Select(e => e.GetString())
            .Should().Contain("null").And.Contain("integer");
    }
}
