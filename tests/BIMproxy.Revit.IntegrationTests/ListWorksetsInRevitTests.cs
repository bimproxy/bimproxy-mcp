// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>End-to-end integration tests for <c>list_worksets</c> against Revit 2027.</summary>
public sealed class ListWorksetsInRevitTests
{
    [Fact]
    public async Task Non_workshared_document_returns_empty_page_with_not_workshared_warning()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement response = await CallAsync(client, "list_worksets", new Dictionary<string, object?>());

        string title = response.GetProperty("document").GetProperty("title").GetString()!;
        title.Should().MatchRegex("^FILE_[0-9]+$");
        response.GetRawText().Should().NotContain("BIMproxy-Test-");
        response.GetProperty("privacy").GetString().Should().Be("protected");
        response.TryGetProperty("units", out _).Should().BeFalse();

        JsonElement data = response.GetProperty("data");
        data.GetProperty("totalCount").GetInt32().Should().Be(0);
        data.GetProperty("items").EnumerateArray().Should().BeEmpty();
        data.TryGetProperty("nextCursor", out _).Should().BeFalse();

        JsonElement[] warnings = response.GetProperty("warnings").EnumerateArray().ToArray();
        warnings.Should().ContainSingle(w => w.GetProperty("code").GetString() == "not_workshared");

        string[] untrusted = response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()!).ToArray();
        untrusted.Should().Contain("data.items[].name").And.Contain("data.items[].owner");
    }

    [Fact]
    public async Task Invalid_limit_is_refused_even_on_non_workshared_document()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolRoutedAsync("list_worksets", new Dictionary<string, object?> { ["limit"] = 0 }, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
