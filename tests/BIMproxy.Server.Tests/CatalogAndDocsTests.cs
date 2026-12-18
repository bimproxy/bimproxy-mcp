// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using BIMproxy.Server.Docs;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

public sealed class CatalogAndDocsTests
{
    [Fact]
    public void Input_schema_is_strict_and_described()
    {
        Tool tool = new McpToolCatalog().Tools.Single(t => t.Name == "list_levels");
        JsonElement schema = tool.InputSchema;

        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        foreach (JsonProperty property in schema.GetProperty("properties").EnumerateObject())
        {
            property.Value.TryGetProperty("description", out _).Should().BeTrue(property.Name + " needs a description for the AI");
        }

        Tool changesTool = new McpToolCatalog().Tools.Single(t => t.Name == "get_changes_since");
        JsonElement changesSchema = changesTool.InputSchema;
        changesSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        changesSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Contain("modelVersion");

        Tool setParamsTool = new McpToolCatalog().Tools.Single(t => t.Name == "set_parameters");
        JsonElement setParamsSchema = setParamsTool.InputSchema;
        setParamsSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        setParamsSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Contain("changes");
        JsonElement changeItemSchema = setParamsSchema.GetProperty("properties").GetProperty("changes").GetProperty("items");
        changeItemSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Contain(["id", "parameter", "value"]);
        foreach (JsonProperty prop in changeItemSchema.GetProperty("properties").EnumerateObject())
        {
            if (prop.Name == "value")
            {
                prop.Value.GetProperty("type").EnumerateArray().Select(e => e.GetString())
                    .Should().Equal(["string", "number", "boolean", "null"], "a typed scalar: null clears an element id");
            }
            else
            {
                prop.Value.TryGetProperty("description", out _).Should().BeTrue(prop.Name + " needs a description for the AI");
            }
        }
    }

    [Fact]
    public void Meta_tools_declare_strict_schemas_and_the_enabling_tools_are_gone()
    {
        var catalog = new McpToolCatalog();
        catalog.Tools.Select(t => t.Name).Should().NotContain(["enable_toolset", "disable_toolset"]);

        Tool describe = catalog.Tools.Single(t => t.Name == "describe_capabilities");
        describe.InputSchema.GetProperty("type").GetString().Should().Be("object");
        describe.InputSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void Committed_tool_reference_matches_the_code()
    {
        string directory = Path.Combine(FindRoot(), "docs", "reference", "tools");
        System.Collections.Generic.IReadOnlyDictionary<string, string> generated = ToolDocsGenerator.GenerateFiles(new McpToolCatalog());

        foreach ((string name, string content) in generated)
        {
            string path = Path.Combine(directory, name);
            File.Exists(path).Should().BeTrue("run scripts/generate-docs.ps1 and commit docs/reference/tools/" + name);
            File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal)
                .Should().Be(content, "run scripts/generate-docs.ps1 and commit docs/reference/tools/" + name);
        }

        Directory.GetFiles(directory).Select(Path.GetFileName)
            .Should().BeEquivalentTo(generated.Keys, "docs/reference/tools holds only generated pages; run scripts/generate-docs.ps1 to remove stale ones");
    }

    [Fact]
    public void Arguments_dictionary_becomes_a_json_object()
    {
        using JsonDocument value = JsonDocument.Parse("12");
        JsonElement json = ToolCallBridge.ToJsonObject(new System.Collections.Generic.Dictionary<string, JsonElement> { ["limit"] = value.RootElement });

        json.GetRawText().Should().Be("{\"limit\":12}");
        ToolCallBridge.ToJsonObject(null).GetRawText().Should().Be("{}");
    }

    private static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
