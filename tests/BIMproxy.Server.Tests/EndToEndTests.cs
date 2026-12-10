// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Launches the real BIMproxy.Server process over stdio with an MCP client, against a fake Revit host.
/// This is the full protocol chain: MCP client → server → secure pipe → host → response.
/// </summary>
public sealed class EndToEndTests : IAsyncLifetime
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_sessions))
        {
            Directory.Delete(_sessions, recursive: true);
        }

        if (Directory.Exists(_logs))
        {
            Directory.Delete(_logs, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Tools_are_listed_with_exact_annotations_and_strict_schema()
    {
        await using McpClient client = await StartServerAsync();

        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        McpClientTool levels = tools.Single(t => t.Name == "list_levels");
        Tool protocol = levels.ProtocolTool;
        protocol.Annotations!.ReadOnlyHint.Should().BeTrue();
        protocol.Annotations.DestructiveHint.Should().BeFalse();
        protocol.Annotations.OpenWorldHint.Should().BeFalse();
        protocol.InputSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        client.ServerInstructions.Should().Contain("untrustedFields");
        client.ServerInstructions.Should().Contain("Call get_model_overview first.");
        client.ServerCapabilities.Tools?.ListChanged.Should().NotBe(true, "optional tools go through the gateway, the tool list never changes (ADR 0022)");
        tools.Select(t => t.Name).Should().Contain(["get_model_overview", "describe_capabilities", "describe_tool", "run_tool", "run_write_tool"]);
        tools.Select(t => t.Name).Should().NotContain(["enable_toolset", "disable_toolset"]);
    }

    [Fact]
    public async Task Server_side_meta_tools_work_without_revit()
    {
        await using McpClient client = await StartServerAsync();
        CallToolResult described = await client.CallToolAsync("describe_capabilities", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        described.IsError.Should().NotBe(true);
        using (JsonDocument doc = JsonDocument.Parse(described.Content.OfType<TextContentBlock>().Single().Text))
        {
            doc.RootElement.TryGetProperty("document", out _).Should().BeFalse();
            doc.RootElement.GetProperty("privacy").GetString().Should().Be("strict");
            doc.RootElement.GetProperty("data").GetProperty("permissions").GetProperty("script").GetString().Should().Be("disabled");
            doc.RootElement.GetProperty("data").GetProperty("toolsets").GetArrayLength().Should().Be(BIMproxy.Contracts.Tools.Toolsets.All.Count);
        }
    }

    private static readonly string[] CoreToolNames =
    [
        "get_model_overview", "describe_capabilities", "describe_tool", "run_tool", "run_write_tool", "list_documents",
        "get_document_info", "query_elements", "get_element", "get_parameters", "list_categories", "list_types",
        "list_families", "list_levels", "list_views", "get_selection", "set_selection", "capture_view", "capture_elements",
        "set_parameters", "delete_elements", "undo_action", "execute_batch", "create_level", "create_wall",
        "place_hosted_instance", "read_chain",
    ];

    [Fact]
    public async Task Tool_list_stays_within_the_size_budget()
    {
        await using McpClient client = await StartServerAsync();

        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Same encoder as the wire (default escaping), so the budget is the real size sent to the client.
        JsonSerializerOptions options = McpJsonUtilities.DefaultOptions;
        (string Name, int Size)[] sizes = tools
            .Select(t => (t.Name, Size: JsonSerializer.Serialize(t.ProtocolTool, options).Length))
            .OrderByDescending(x => x.Size)
            .ToArray();
        string largest = string.Join(", ", sizes.Take(5).Select(x => $"{x.Name}={x.Size}"));
        int total = JsonSerializer.Serialize(new ListToolsResult { Tools = [.. tools.Select(t => t.ProtocolTool)] }, options).Length;

        tools.Count.Should().BeLessThanOrEqualTo(27, "keeps the core tool list at 27 tools (26 of ADR 0022 plus read_chain, ADR 0030)");
        tools.Select(t => t.Name).Should().BeEquivalentTo(CoreToolNames, "the exact core list of ADR 0022");
        total.Should().BeLessThanOrEqualTo(36_325, "tools/list is sent with every conversation (listed schemas; +328 for the point references of create_wall: 35995 before, 36323 after, still +328); total=" + total + ", five largest: " + largest);
        sizes.Should().OnlyContain(x => x.Size <= 2_900, "one core tool must stay small; five largest: " + largest);
        sizes.Single(x => x.Name == "query_elements").Size.Should().BeLessThanOrEqualTo(1_900, "the most used tool is kept small: its description and schema are sent with every conversation; five largest: " + largest);
    }

    [Fact]
    public async Task Every_optional_tool_is_reachable_through_describe_tool_and_the_right_gateway()
    {
        await using McpClient client = await StartServerAsync();
        var failures = new List<string>();

        // Batches of 10, as the server instructions recommend: one call per tool would trip the 120 calls/min breaker.
        foreach (ToolDescriptor[] batch in ToolCatalog.All.Where(t => t.Toolset != Toolsets.Core).Chunk(10))
        {
            CallToolResult result = await client.CallToolAsync(
                "describe_tool",
                new Dictionary<string, object?> { ["tools"] = batch.Select(d => d.Name).ToArray() },
                cancellationToken: TestContext.Current.CancellationToken);
            string text = result.Content.OfType<TextContentBlock>().Single().Text;
            using JsonDocument doc = JsonDocument.Parse(text);
            if (result.IsError == true || !doc.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            {
                failures.Add(string.Join(",", batch.Select(d => d.Name)) + ": describe_tool failed: " + text);
                continue;
            }

            foreach (JsonElement item in data.EnumerateArray())
            {
                string name = item.GetProperty("name").GetString()!;
                ToolDescriptor descriptor = batch.Single(d => d.Name == name);
                string expected = descriptor.Risk == RiskLevel.Read ? "run_tool" : "run_write_tool";
                string? callWith = item.GetProperty("callWith").GetString();
                if (!string.Equals(callWith, expected, StringComparison.Ordinal))
                {
                    failures.Add($"{descriptor.Name}: callWith {callWith}, expected {expected}");
                }

                if (item.GetProperty("inputSchema").GetProperty("type").GetString() != "object")
                {
                    failures.Add(descriptor.Name + ": no input schema");
                }
            }

            if (data.GetArrayLength() != batch.Length)
            {
                failures.Add(string.Join(",", batch.Select(d => d.Name)) + $": {data.GetArrayLength()} descriptions for {batch.Length} tools");
            }
        }

        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task List_levels_goes_through_the_whole_chain_unchanged()
    {
        await using var revit = new FakeRevitHost(_sessions);
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolAsync("list_levels", new Dictionary<string, object?> { ["limit"] = 10 }, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        text.Should().Be(FakeRevitHost.CannedResultText());
        revit.Calls.Should().ContainSingle().Which.Arguments.GetProperty("limit").GetInt32().Should().Be(10);
        revit.Calls.Single().CallId.Should().HaveLength(32);
    }

    [Fact]
    public async Task Without_revit_the_ai_gets_an_actionable_error()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using JsonDocument json = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        json.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("revit_unavailable");
        json.RootElement.GetProperty("error").GetProperty("hint").GetString().Should().Contain("start Revit");
    }

    [Fact]
    public async Task Unknown_tool_is_a_structured_error()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolAsync("drop_database", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("tool_not_found");
    }

    private Task<McpClient> StartServerAsync()
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = _sessions,
                ["BIMPROXY_LOG_DIR"] = _logs,
            },
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
