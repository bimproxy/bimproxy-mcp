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
/// Integration tests for language-independent category resolution and <c>list_categories</c> against Revit 2027
/// in both English (<c>start-revit.ps1 -Language ENU</c>) and French (<c>start-revit.ps1 -Language FRA</c>).
/// </summary>
public sealed class ListCategoriesInRevitTests
{
    [Fact]
    public async Task Lists_categories_ordered_by_builtin_id_and_excludes_internal_by_default()
    {
        await using McpClient client = await StartServerAsync();

        var allItems = new List<JsonElement>();
        string? cursor = null;
        JsonElement firstResponse = default;

        do
        {
            var arguments = new Dictionary<string, object?> { ["limit"] = 500 };
            if (cursor is not null)
            {
                arguments["cursor"] = cursor;
            }

            JsonElement response = await CallAsync(client, "list_categories", arguments);
            if (firstResponse.ValueKind == JsonValueKind.Undefined)
            {
                firstResponse = response;
            }

            JsonElement data = response.GetProperty("data");
            allItems.AddRange(data.GetProperty("items").EnumerateArray());
            cursor = data.TryGetProperty("nextCursor", out JsonElement next) ? next.GetString() : null;
        }
        while (cursor is not null);

        firstResponse.GetProperty("privacy").GetString().Should().Be("protected");
        firstResponse.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
        firstResponse.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString())
            .Should().Contain("data.items[].category.name");

        allItems.Count.Should().BeGreaterThan(50);
        string[] builtInIds = allItems.Select(i => i.GetProperty("category").GetProperty("builtIn").GetString()!).ToArray();
        builtInIds.Should().BeInAscendingOrder(StringComparer.Ordinal);
        allItems.Should().OnlyContain(i => i.GetProperty("kind").GetString() != "internal");
        allItems.All(i => !i.TryGetProperty("hasElements", out _)).Should().BeTrue();

        JsonElement walls = allItems.Single(i => i.GetProperty("category").GetProperty("builtIn").GetString() == "OST_Walls");
        walls.GetProperty("kind").GetString().Should().Be("model");
        AssertWallsDisplayName(walls.GetProperty("category").GetProperty("name").GetString()!);
    }

    [Theory]
    [InlineData("OST_Walls")]
    [InlineData("WALLS")]
    [InlineData("murs")]
    public async Task Resolves_walls_by_id_english_and_french_regardless_of_revit_language(string query)
    {
        await using McpClient client = await StartServerAsync();

        JsonElement response = await CallAsync(client, "list_categories", new Dictionary<string, object?> { ["category"] = query });
        JsonElement data = response.GetProperty("data");

        data.GetProperty("totalCount").GetInt32().Should().Be(1);
        JsonElement item = data.GetProperty("items")[0];
        item.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Walls");
        AssertWallsDisplayName(item.GetProperty("category").GetProperty("name").GetString()!);
    }

    [Fact]
    public async Task Resolves_french_accented_category_without_accents()
    {
        await using McpClient client = await StartServerAsync();

        // "Pièces" (OST_Rooms) is unambiguous in French Revit; "Fenêtres" is genuinely ambiguous (OST_Viewports + OST_Windows).
        JsonElement response = await CallAsync(client, "list_categories", new Dictionary<string, object?> { ["category"] = "pieces" });
        JsonElement item = response.GetProperty("data").GetProperty("items")[0];

        item.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Rooms");
    }

    [Fact]
    public async Task Include_counts_reports_has_elements_only_when_requested()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement withoutCounts = await CallAsync(client, "list_categories", new Dictionary<string, object?>
        {
            ["category"] = "OST_Levels",
        });
        withoutCounts.GetProperty("data").GetProperty("items")[0].TryGetProperty("hasElements", out _).Should().BeFalse();

        JsonElement withCounts = await CallAsync(client, "list_categories", new Dictionary<string, object?>
        {
            ["category"] = "OST_Levels",
            ["includeCounts"] = true,
        });
        JsonElement levelCategory = withCounts.GetProperty("data").GetProperty("items")[0];
        levelCategory.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Levels");
        levelCategory.GetProperty("hasElements").GetBoolean().Should().BeTrue("the BIMproxy test models always have 5 levels");
    }

    [Fact]
    public async Task Kind_filter_works_and_rejects_unknown_kind()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement annotation = await CallAsync(client, "list_categories", new Dictionary<string, object?>
        {
            ["kind"] = "annotation",
            ["limit"] = 20,
        });
        annotation.GetProperty("data").GetProperty("items").EnumerateArray().ToArray()
            .Should().NotBeEmpty()
            .And.OnlyContain(i => i.GetProperty("kind").GetString() == "annotation");

        JsonElement internalCategories = await CallAsync(client, "list_categories", new Dictionary<string, object?>
        {
            ["kind"] = "internal",
            ["limit"] = 20,
        });
        internalCategories.GetProperty("data").GetProperty("items").EnumerateArray().ToArray()
            .Should().NotBeEmpty()
            .And.OnlyContain(i => i.GetProperty("kind").GetString() == "internal");

        CallToolResult invalid = await client.CallToolRoutedAsync("list_categories", new Dictionary<string, object?> { ["kind"] = "bogus" }, cancellationToken: TestContext.Current.CancellationToken);
        invalid.IsError.Should().BeTrue();
        invalid.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
    }

    [Fact]
    public async Task Unknown_and_ambiguous_category_names_return_structured_errors()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult notFound = await client.CallToolRoutedAsync("list_categories", new Dictionary<string, object?> { ["category"] = "Walz" }, cancellationToken: TestContext.Current.CancellationToken);
        notFound.IsError.Should().BeTrue();
        using (JsonDocument errorDoc = JsonDocument.Parse(notFound.Content.OfType<TextContentBlock>().Single().Text))
        {
            JsonElement error = errorDoc.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("invalid_arguments");
            error.GetProperty("details").GetProperty("suggestions").GetString().Should().Contain("OST_Walls");
        }

        CallToolResult ambiguous = await client.CallToolRoutedAsync("list_categories", new Dictionary<string, object?> { ["category"] = "Plafonds" }, cancellationToken: TestContext.Current.CancellationToken);
        ambiguous.IsError.Should().BeTrue();
        using (JsonDocument errorDoc = JsonDocument.Parse(ambiguous.Content.OfType<TextContentBlock>().Single().Text))
        {
            JsonElement error = errorDoc.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("ambiguous_name");
            string candidates = error.GetProperty("details").GetProperty("candidates").GetString()!;
            candidates.Should().Contain("OST_Ceilings").And.Contain("OST_gbXML_Ceiling");
        }
    }

    private static void AssertWallsDisplayName(string actual)
    {
        string? expected = Environment.GetEnvironmentVariable("BIMPROXY_EXPECTED_WALLS_LABEL");
        if (!string.IsNullOrWhiteSpace(expected))
        {
            actual.Should().Be(expected);
        }
        else
        {
            actual.Should().BeOneOf("Walls", "Murs");
        }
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
