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

/// <summary>End-to-end integration tests for <c>list_phases</c> against Revit 2027.</summary>
public sealed class ListPhasesInRevitTests
{
    [Fact]
    public async Task Lists_the_phases_of_the_test_model_in_sequence_order()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement response = await CallAsync(client, "list_phases", new Dictionary<string, object?>());

        string title = response.GetProperty("document").GetProperty("title").GetString()!;
        title.Should().MatchRegex("^FILE_[0-9]+$");
        response.GetRawText().Should().NotContain("BIMproxy-Test-");
        response.GetProperty("privacy").GetString().Should().Be("protected");
        response.TryGetProperty("units", out _).Should().BeFalse();

        JsonElement data = response.GetProperty("data");
        int totalCount = data.GetProperty("totalCount").GetInt32();
        totalCount.Should().BeGreaterThanOrEqualTo(1);

        JsonElement[] items = data.GetProperty("items").EnumerateArray().ToArray();
        items.Should().HaveCount(totalCount);
        items.Select(i => i.GetProperty("sequence").GetInt32()).Should().Equal(Enumerable.Range(1, totalCount));
        items.Should().OnlyContain(i =>
            i.GetProperty("element").GetProperty("id").GetInt64() >= 0 &&
            i.GetProperty("element").GetProperty("uniqueId").GetString()!.Length > 0 &&
            i.GetProperty("name").GetString()!.Length > 0);
        response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.items[].name");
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
