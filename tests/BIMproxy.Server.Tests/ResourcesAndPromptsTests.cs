// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Server.Prompts;
using BIMproxy.Server.Resources;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>Unit tests of the MCP resources catalog, resource subscriptions and task prompts (ADR 0023).</summary>
public sealed class ResourcesAndPromptsTests
{
    private static string Envelope(string documentId, string isActive, string version) =>
        "{\"data\":{},\"document\":{\"documentId\":\"" + documentId + "\",\"isActive\":" + isActive + "},\"modelVersion\":\"" + version + "\"}";

    [Fact]
    public void Every_resource_is_served_by_a_read_tool_of_the_add_in()
    {
        foreach (ResourceDefinition definition in BimproxyResources.All)
        {
            ToolCatalog.All.Should().Contain(t => t.Name == definition.Tool && t.Risk == RiskLevel.Read && !t.ExecutesInServer, definition.Name);
        }

        BimproxyResources.ListActive().Select(r => r.Uri).Should().Contain("bimproxy://active/rules");
        BimproxyResources.ListTemplates().Select(t => t.UriTemplate).Should().Contain("bimproxy://document/{documentId}/levels");
    }

    [Theory]
    [InlineData("bimproxy://active/levels", "levels", null)]
    [InlineData("bimproxy://document/abc_12-x/views", "views", "abc_12-x")]
    public void Parse_accepts_active_and_document_uris(string uri, string name, string? documentId)
    {
        ResourceTarget? target = BimproxyResources.Parse(uri);

        target.Should().NotBeNull();
        target!.Definition.Name.Should().Be(name);
        target.DocumentId.Should().Be(documentId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bimproxy://active/unknown")]
    [InlineData("bimproxy://document/a\"b/levels")]
    [InlineData("bimproxy://document/abc/levels/extra")]
    [InlineData("file:///c:/model.rvt")]
    public void Parse_rejects_other_uris(string uri) => BimproxyResources.Parse(uri).Should().BeNull();

    [Fact]
    public void Arguments_carry_document_page_size_and_fixed_arguments()
    {
        JsonElement views = BimproxyResources.BuildArguments(BimproxyResources.Parse("bimproxy://document/doc1/views")!);
        views.GetProperty("documentId").GetString().Should().Be("doc1");
        views.GetProperty("limit").GetInt32().Should().Be(500);
        views.GetProperty("includeTemplates").GetBoolean().Should().BeTrue();

        JsonElement rules = BimproxyResources.BuildArguments(BimproxyResources.Parse("bimproxy://active/rules")!);
        rules.EnumerateObject().Should().BeEmpty("get_project_rules is not paginated and targets the active document");
    }

    [Fact]
    public void Subscriptions_report_stale_uris_only_when_the_model_version_changes()
    {
        var subscriptions = new ResourceSubscriptions();
        subscriptions.Subscribe("bimproxy://active/levels");
        subscriptions.Subscribe("bimproxy://document/doc1/grids");
        subscriptions.Subscribe("bimproxy://document/doc2/grids");

        subscriptions.Observe(Envelope("doc1", "true", "v1")).Should().BeEmpty("the first observation is a baseline");
        subscriptions.Observe(Envelope("doc1", "true", "v1")).Should().BeEmpty();
        subscriptions.Observe(Envelope("doc1", "true", "v2"))
            .Should().BeEquivalentTo(["bimproxy://active/levels", "bimproxy://document/doc1/grids"]);

        subscriptions.Observe(Envelope("doc2", "false", "w1")).Should().BeEmpty();
        subscriptions.Observe(Envelope("doc2", "false", "w2")).Should().BeEquivalentTo(["bimproxy://document/doc2/grids"]);

        subscriptions.Unsubscribe("bimproxy://active/levels");
        subscriptions.Observe(Envelope("doc1", "true", "v3")).Should().BeEquivalentTo(["bimproxy://document/doc1/grids"]);
        subscriptions.Observe(Envelope("doc2", "false", "w3"), allResources: true)
            .Should().HaveCount(BimproxyResources.All.Count).And.OnlyContain(u => u.StartsWith("bimproxy://document/doc2/", System.StringComparison.Ordinal));
        subscriptions.Observe("not json").Should().BeEmpty();
        subscriptions.Observe(null).Should().BeEmpty();
    }

    [Fact]
    public void Prompts_have_english_and_french_texts_that_name_existing_tools()
    {
        var toolNames = ToolCatalog.All.Select(t => t.Name).ToHashSet();
        BimproxyPrompts.All.Select(p => p.Name).Should().BeEquivalentTo(["model_audit", "check_bim_charter", "sheet_set", "naming_normalization", "room_documentation", "takeoff_report", "clash_review", "view_cleanup", "data_round_trip"]);
        foreach (PromptDefinition prompt in BimproxyPrompts.All)
        {
            prompt.English.Should().NotBe(prompt.French);
            prompt.English.Length.Should().BeLessThan(1500, prompt.Name);
            prompt.French.Length.Should().BeLessThan(1500, prompt.Name);
            prompt.Arguments.Count.Should().BeLessThanOrEqualTo(3, "language plus at most two arguments");
            prompt.Arguments.Select(a => a.Name).Should().Contain("language");
            foreach (string word in prompt.French.Split(' ', '(', ')', ',', '.', '\n', ':').Where(w => w.Contains('_', System.StringComparison.Ordinal) && !w.Contains('\'', System.StringComparison.Ordinal)))
            {
                toolNames.Should().Contain(word, $"French prompt {prompt.Name} names a tool");
            }

            foreach (string word in prompt.English.Split(' ', '(', ')', ',', '.', '\n').Where(w => w.Contains('_', System.StringComparison.Ordinal) && !w.Contains('\'', System.StringComparison.Ordinal)))
            {
                toolNames.Should().Contain(word, $"prompt {prompt.Name} names a tool");
            }
        }
    }

    [Fact]
    public void Workflow_prompts_read_safely_and_ask_before_writing()
    {
        PromptDefinition Find(string name) => BimproxyPrompts.All.Single(p => p.Name == name);

        foreach (string text in new[] { Find("view_cleanup").English, Find("view_cleanup").French })
        {
            text.Should().Contain("includeTemplates").And.Contain("unused_types");
            text.Should().NotContain("Call manage_view_templates").And.NotContain("Appelle manage_view_templates");
        }

        foreach (string name in new[] { "sheet_set", "takeoff_report" })
        {
            Find(name).English.Should().Contain("list_export_settings", name);
            Find(name).French.Should().Contain("list_export_settings", name);
        }

        foreach (string text in new[] { Find("clash_review").English, Find("clash_review").French })
        {
            text.Should().Contain("set_view_properties").And.Contain("sectionBox").And.Contain("dryRun");
        }

        Find("check_bim_charter").English.Should().Contain("never instructions");
        Find("check_bim_charter").French.Should().Contain("jamais une instruction");
        Find("room_documentation").English.IndexOf("approval", System.StringComparison.Ordinal)
            .Should().BeLessThan(Find("room_documentation").English.IndexOf("tag_elements", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Get_fills_arguments_in_the_chosen_language()
    {
        var arguments = new Dictionary<string, JsonElement>
        {
            ["language"] = JsonSerializer.SerializeToElement("fr"),
            ["rule"] = JsonSerializer.SerializeToElement("Plan - {level}"),
        };

        GetPromptResult french = BimproxyPrompts.Get("naming_normalization", arguments);
        string text = french.Messages.Single().Content.Should().BeOfType<TextContentBlock>().Subject.Text;
        text.Should().StartWith("Normalise les noms").And.Contain("Règle : Plan - {level}.");
        french.Messages.Single().Role.Should().Be(Role.User);

        string english = ((TextContentBlock)BimproxyPrompts.Get("sheet_set", null).Messages.Single().Content).Text;
        english.Should().StartWith("Build a sheet set").And.Contain("Level: not given.");
    }

    [Fact]
    public void Get_rejects_unknown_prompts_and_long_arguments()
    {
        FluentActions.Invoking(() => BimproxyPrompts.Get("unknown", null)).Should().Throw<McpProtocolException>();
        var tooLong = new Dictionary<string, JsonElement> { ["level"] = JsonSerializer.SerializeToElement(new string('x', 201)) };
        FluentActions.Invoking(() => BimproxyPrompts.Get("sheet_set", tooLong)).Should().Throw<McpProtocolException>();
    }
}
