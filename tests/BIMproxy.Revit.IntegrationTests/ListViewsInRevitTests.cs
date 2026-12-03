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

/// <summary>End-to-end integration tests for <c>list_views</c> against Revit 2027.</summary>
public sealed class ListViewsInRevitTests
{
    private static readonly string[] ExcludedTypes = ["ProjectBrowser", "SystemBrowser", "Internal", "Undefined", "DrawingSheet"];

    [Fact]
    public async Task Lists_views_without_templates_or_excluded_types_and_with_floor_plan_per_level()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement levelsResponse = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        long[] levelIds = levelsResponse.GetProperty("data").GetProperty("items")
            .EnumerateArray()
            .Select(l => l.GetProperty("element").GetProperty("id").GetInt64())
            .ToArray();

        JsonElement response = await CallAsync(client, "list_views", new Dictionary<string, object?> { ["limit"] = 500 });

        string title = response.GetProperty("document").GetProperty("title").GetString()!;
        title.Should().MatchRegex("^FILE_[0-9]+$");
        response.GetRawText().Should().NotContain("BIMproxy-Test-");
        response.GetProperty("privacy").GetString().Should().Be("protected");
        response.TryGetProperty("units", out _).Should().BeFalse();

        JsonElement[] items = response.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        items.Should().NotBeEmpty();
        items.Should().OnlyContain(v => !v.GetProperty("isTemplate").GetBoolean());
        items.Should().OnlyContain(v => !ExcludedTypes.Contains(v.GetProperty("viewType").GetString()!, StringComparer.Ordinal));

        long[] floorPlanLevelIds = items
            .Where(v => v.GetProperty("viewType").GetString() == "FloorPlan" && v.TryGetProperty("level", out _))
            .Select(v => v.GetProperty("level").GetProperty("id").GetInt64())
            .Distinct()
            .ToArray();
        floorPlanLevelIds.Should().Contain(levelIds);

        response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.items[].name");
    }

    [Fact]
    public async Task Filters_by_view_type_case_insensitively()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement response = await CallAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = "floorplan" });

        JsonElement[] items = response.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        items.Should().NotBeEmpty();
        items.Should().OnlyContain(v => v.GetProperty("viewType").GetString() == "FloorPlan");
        items.Should().OnlyContain(v => v.GetProperty("scale").GetInt32() > 0);
    }

    [Fact]
    public async Task Invalid_view_type_returns_invalid_arguments_with_valid_values()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolRoutedAsync("list_views", new Dictionary<string, object?> { ["viewType"] = "NotAViewType" }, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        using JsonDocument json = JsonDocument.Parse(text);
        JsonElement error = json.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("invalid_arguments");
        error.GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace();
        error.GetProperty("details").GetProperty("validValues").GetString().Should().Contain("FloorPlan");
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
