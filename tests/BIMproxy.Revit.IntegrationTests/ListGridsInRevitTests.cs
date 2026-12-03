// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end integration tests for <c>list_grids</c> against Revit 2027.
/// Expected grids in the generated test models: <c>1</c> (straight, 15 m) and <c>A</c> (straight, 20 m).
/// </summary>
public sealed class ListGridsInRevitTests
{
    [Fact]
    public async Task Lists_the_grids_of_the_test_model_in_ordinal_order()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement response = await CallAsync(client, "list_grids", new Dictionary<string, object?>());

        string title = response.GetProperty("document").GetProperty("title").GetString()!;
        title.Should().MatchRegex("^FILE_[0-9]+$");
        response.GetRawText().Should().NotContain("BIMproxy-Test-");
        response.GetProperty("privacy").GetString().Should().Be("protected");

        JsonElement data = response.GetProperty("data");
        Assert.SkipUnless(data.GetProperty("totalCount").GetInt32() == 2, "Grid test requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (2 grids 1 and A).");
        data.GetProperty("totalCount").GetInt32().Should().Be(2);
        JsonElement[] items = data.GetProperty("items").EnumerateArray().ToArray();
        items.Select(i => i.GetProperty("name").GetString()).Should().Equal("1", "A");
        items.Select(i => i.GetProperty("isCurved").GetBoolean()).Should().Equal(false, false);
        items.Select(i => i.GetProperty("length").GetDouble()).Should().Equal(15.0, 20.0);
        items.Should().OnlyContain(i => i.GetProperty("element").GetProperty("id").GetInt64() > 0 && i.GetProperty("element").GetProperty("uniqueId").GetString()!.Length > 0);

        response.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        response.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");
        response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.items[].name");
    }

    [Fact]
    public async Task Pagination_visits_every_grid_once()
    {
        await using McpClient client = await StartServerAsync();
        JsonElement check = (await CallAsync(client, "list_grids", new Dictionary<string, object?>())).GetProperty("data");
        Assert.SkipUnless(check.GetProperty("totalCount").GetInt32() == 2, "Grid pagination test requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (2 grids 1 and A).");

        var names = new List<string>();
        string? cursor = null;
        int pages = 0;
        do
        {
            var arguments = new Dictionary<string, object?> { ["limit"] = 1 };
            if (cursor is not null)
            {
                arguments["cursor"] = cursor;
            }

            JsonElement data = (await CallAsync(client, "list_grids", arguments)).GetProperty("data");
            names.AddRange(data.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!));
            cursor = data.TryGetProperty("nextCursor", out JsonElement next) ? next.GetString() : null;
            pages++;
        }
        while (cursor is not null);

        pages.Should().Be(2);
        names.Should().Equal("1", "A");
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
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
