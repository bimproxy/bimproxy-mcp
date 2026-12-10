// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// <c>read_chain</c> (ADR 0030) against Revit 2027 on whatever test model is open: the chain gives the same answer as the
/// direct reads it replaces (with pages the server follows itself and a join on level ids), each inner call is journaled
/// by the add-in under its own tool name with the chain id and step, and the result is anonymized like any response.
/// Read-only: nothing is changed in the model.
/// </summary>
public sealed class ReadChainInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string RevealMethod = IpcProtocol.DevMethodPrefix + "reveal";

    [Fact]
    public async Task A_chain_counts_elements_per_level_like_the_direct_reads()
    {
        await using McpClient client = await StartServerAsync();

        // A real client builds the arguments from the advertised schema: 'return' must be declared an object.
        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        tools.Single(t => t.Name == "read_chain").ProtocolTool.InputSchema
            .GetProperty("properties").GetProperty("return").GetProperty("type").GetString().Should().Be("object");

        // The direct way: every level, every element with a level, joined by the test.
        List<JsonElement> levels = await ReadAllAsync(client, "list_levels", new Dictionary<string, object?> { ["limit"] = 2 });
        List<JsonElement> elements = await ReadAllAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls", "OST_Floors", "OST_Doors" }, ["fields"] = new[] { "level" } });
        Assert.SkipUnless(levels.Count > 1, "The open test model needs at least two levels.");
        Dictionary<long, string> levelNames = levels.ToDictionary(l => l.GetProperty("element").GetProperty("id").GetInt64(), l => l.GetProperty("name").GetString()!);
        Dictionary<string, int> expected = elements
            .Where(e => e.TryGetProperty("levelId", out JsonElement id) && levelNames.ContainsKey(id.GetInt64()))
            .GroupBy(e => levelNames[e.GetProperty("levelId").GetInt64()], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        // The chain: list_levels with 2 per page (the server follows the cursors), then the join and the count.
        CallToolResult result = await client.CallToolAsync(
            "read_chain",
            Parse(
                "{\"steps\":[" +
                "{\"tool\":\"list_levels\",\"arguments\":{\"limit\":2}}," +
                "{\"tool\":\"query_elements\",\"arguments\":{\"categories\":[\"OST_Walls\",\"OST_Floors\",\"OST_Doors\"],\"fields\":[\"level\"]}}]," +
                "\"return\":{\"from\":\"$2.data.items\",\"join\":[{\"from\":\"$1.data.items\",\"on\":\"levelId\",\"equals\":\"element.id\",\"as\":\"level\"}]," +
                "\"groupBy\":[\"level.name\"],\"count\":true}}"),
            cancellationToken: TestContext.Current.CancellationToken);

        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument doc = JsonDocument.Parse(text);
        JsonElement root = doc.RootElement;
        Dictionary<string, int> actual = root.GetProperty("data").GetProperty("groups").EnumerateArray().ToDictionary(
            g => g.GetProperty("key").GetProperty("level").GetProperty("name").GetString()!,
            g => g.GetProperty("count").GetInt32(),
            StringComparer.Ordinal);
        actual.Should().BeEquivalentTo(expected);
        root.GetProperty("privacy").GetString().Should().Be("protected");
        root.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
        text.Should().NotContain("BIMproxy-Test-");
        root.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.groups[].key.level.name");
        root.GetProperty("modelVersion").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Each_inner_call_is_journaled_with_the_chain_id_and_step()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        CallToolResult result = await client.CallToolAsync(
            "read_chain",
            Parse(
                "{\"steps\":[{\"tool\":\"list_levels\",\"arguments\":{\"limit\":1}}," +
                "{\"tool\":\"get_element\",\"arguments\":{\"ids\":\"$1.data.items[*].element.id\"}}]," +
                "\"return\":{\"from\":\"$2.data.elements\",\"count\":true}}"),
            cancellationToken: TestContext.Current.CancellationToken);

        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        using (JsonDocument doc = JsonDocument.Parse(text))
        {
            doc.RootElement.GetProperty("data").GetProperty("count").GetInt32().Should().BeGreaterThan(0);
        }

        JsonElement journal = await dev.Connection.SendRequestAsync(RevealMethod, ParseElement("{\"action\":\"recentJournal\"}"), TestContext.Current.CancellationToken);
        JsonElement[] recent = [.. journal.GetProperty("recentJournal").EnumerateArray()];
        string chainId = recent
            .Where(e => e.TryGetProperty("chainId", out JsonElement id) && id.ValueKind == JsonValueKind.String)
            .Select(e => e.GetProperty("chainId").GetString()!)
            .First();
        JsonElement[] inner = [.. recent.Where(e => e.TryGetProperty("chainId", out JsonElement id) && id.GetString() == chainId)];

        inner.Length.Should().BeGreaterThan(2, "one call per page of levels (limit 1), then get_element");
        inner.Select(e => e.GetProperty("tool").GetString()).Distinct().Should().BeEquivalentTo(["list_levels", "get_element"]);
        inner.Where(e => e.GetProperty("tool").GetString() == "get_element").Should().OnlyContain(e => e.GetProperty("chainStep").GetInt32() == 2);
        inner.Count(e => e.GetProperty("hasChainDefinition").GetBoolean()).Should().Be(1, "the definition is journaled once, with the first inner call");
        inner.Single(e => e.GetProperty("hasChainDefinition").GetBoolean()).GetProperty("chainStep").GetInt32().Should().Be(1);
        recent.Should().NotContain(e => e.GetProperty("tool").GetString() == "read_chain", "read_chain runs in the server: only its reads are journaled");
    }

    private static async Task<List<JsonElement>> ReadAllAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var items = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var call = new Dictionary<string, object?>(arguments);
            if (cursor is not null)
            {
                call["cursor"] = cursor;
            }

            CallToolResult result = await client.CallToolRoutedAsync(tool, call, cancellationToken: TestContext.Current.CancellationToken);
            result.IsError.Should().NotBe(true, Text(result));
            using JsonDocument doc = JsonDocument.Parse(Text(result));
            JsonElement data = doc.RootElement.GetProperty("data");
            items.AddRange(data.GetProperty("items").EnumerateArray().Select(i => i.Clone()));
            cursor = data.TryGetProperty("nextCursor", out JsonElement next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);

        return items;
    }

    private static Dictionary<string, object?> Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
    }

    private static JsonElement ParseElement(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
    }

    private static Task<McpClient> StartServerAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
