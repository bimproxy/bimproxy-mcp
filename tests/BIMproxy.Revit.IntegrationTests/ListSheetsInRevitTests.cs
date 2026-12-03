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
/// End-to-end integration tests for <c>list_sheets</c> against Revit 2027.
/// Expected sheets in the generated test models: <c>A-101</c> "Ground floor plan" and placeholder <c>A-900</c> "Details".
/// </summary>
public sealed class ListSheetsInRevitTests
{
    [Fact]
    public async Task Lists_the_sheets_of_the_test_model_in_number_order()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement response = await CallAsync(client, "list_sheets", new Dictionary<string, object?>());

        string title = response.GetProperty("document").GetProperty("title").GetString()!;
        title.Should().MatchRegex("^FILE_[0-9]+$");
        response.GetRawText().Should().NotContain("BIMproxy-Test-");
        response.GetProperty("privacy").GetString().Should().Be("protected");
        response.TryGetProperty("units", out _).Should().BeFalse();

        JsonElement[] items = response.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            items.Any(s => s.GetProperty("number").GetString() == "A-900"),
            "Sheets fixture test requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (sheets A-101 and placeholder A-900).");
        JsonElement planSheet = items.Single(s => s.GetProperty("number").GetString() == "A-101");
        planSheet.GetProperty("name").GetString().Should().Be("Ground floor plan");
        planSheet.GetProperty("isPlaceholder").GetBoolean().Should().BeFalse();
        planSheet.GetProperty("placedViewCount").GetInt32().Should().Be(0);
        planSheet.GetProperty("element").GetProperty("id").GetInt64().Should().BeGreaterThan(0);

        JsonElement placeholderSheet = items.Single(s => s.GetProperty("number").GetString() == "A-900");
        placeholderSheet.GetProperty("name").GetString().Should().Be("Details");
        placeholderSheet.GetProperty("isPlaceholder").GetBoolean().Should().BeTrue();
        placeholderSheet.GetProperty("placedViewCount").GetInt32().Should().Be(0);
        placeholderSheet.GetProperty("element").GetProperty("id").GetInt64().Should().BeGreaterThan(0);

        string[] numbers = items.Select(s => s.GetProperty("number").GetString()!).ToArray();
        numbers.Should().BeInAscendingOrder(StringComparer.Ordinal);

        string[] untrusted = response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()!).ToArray();
        untrusted.Should().Contain("data.items[].number").And.Contain("data.items[].name");
    }

    [Fact]
    public async Task Title_block_parameters_come_with_the_sheets_in_one_read_and_only_on_request()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement plain = await CallAsync(client, "list_sheets", new Dictionary<string, object?>());
        plain.GetProperty("data").GetProperty("items").EnumerateArray().Select(s => s.TryGetProperty("titleBlock", out _)).Should().OnlyContain(has => !has);

        JsonElement response = await CallAsync(client, "list_sheets", new Dictionary<string, object?> { ["includeTitleBlock"] = true });
        JsonElement[] items = response.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(items.Length > 0, "Requires a model with sheets (BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt).");
        items.Select(s => s.TryGetProperty("titleBlock", out _)).Should().OnlyContain(has => has);

        // Every sheet shows its own parameters (sheet number, name...) next to the ones of its title block, as typed parameter values.
        JsonElement planSheet = items.FirstOrDefault(s => s.GetProperty("number").GetString() == "A-101");
        if (planSheet.ValueKind == JsonValueKind.Object)
        {
            JsonElement titleBlock = planSheet.GetProperty("titleBlock");
            titleBlock.GetProperty("sheetParameters").GetArrayLength().Should().BeGreaterThan(0);
            titleBlock.GetProperty("sheetParameters").EnumerateArray().Select(p => p.TryGetProperty("value", out _)).Should().OnlyContain(has => has);
        }

        string[] untrusted = response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()!).ToArray();
        untrusted.Should().Contain("data.items[].titleBlock.sheetParameters[].value").And.Contain("data.items[].titleBlock.titleBlockParameters[].value");
        response.GetRawText().Should().NotContain("BIMproxy-Test-");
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
