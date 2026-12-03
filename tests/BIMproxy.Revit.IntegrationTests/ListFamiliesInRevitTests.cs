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

/// <summary>End-to-end tests of <c>list_families</c> and <c>list_types</c> against Revit 2027.</summary>
public sealed class ListFamiliesInRevitTests
{
    [Fact]
    public async Task Families_cover_system_and_loadable_families_with_type_counts()
    {
        await using McpClient client = await StartServerAsync();

        // Large pages are shrunk to the response budget and continue with nextCursor: read every page.
        var all = new List<JsonElement>();
        string? cursor = null;
        JsonElement response;
        do
        {
            var arguments = new Dictionary<string, object?> { ["limit"] = 500 };
            if (cursor is not null)
            {
                arguments["cursor"] = cursor;
            }

            response = await CallAsync(client, "list_families", arguments);
            response.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
            JsonElement data = response.GetProperty("data");
            all.AddRange(data.GetProperty("items").EnumerateArray().Select(i => i.Clone()));
            cursor = data.TryGetProperty("nextCursor", out JsonElement next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);

        JsonElement[] items = all.ToArray();
        items.Should().Contain(f => f.GetProperty("category").GetProperty("builtIn").GetString() == "OST_Walls" && !f.GetProperty("isLoadable").GetBoolean());
        items.Where(f => f.GetProperty("isLoadable").GetBoolean())
            .Should().OnlyContain(f => f.GetProperty("element").GetProperty("id").GetInt64() > 0);
        items.Should().OnlyContain(f => f.GetProperty("typeCount").GetInt32() > 0);

        JsonElement walls = await CallAsync(client, "list_families", new Dictionary<string, object?> { ["category"] = "Walls" });
        walls.GetProperty("data").GetProperty("items").EnumerateArray()
            .Should().OnlyContain(f => f.GetProperty("category").GetProperty("builtIn").GetString() == "OST_Walls");
    }

    [Fact]
    public async Task Types_are_filtered_by_category_and_family_and_include_the_type_of_a_placed_wall()
    {
        await using McpClient client = await StartServerAsync();
        JsonElement wallsResponse = await CallAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1 });
        JsonElement[] placedWalls = wallsResponse.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipWhen(placedWalls.Length == 0, "Requires a model with walls (Levels, Offset or Building); the active model, e.g. the MEP model, has none.");
        JsonElement wall = placedWalls[0];
        long typeId = wall.GetProperty("typeId").GetInt64();
        string familyName = wallsResponse.GetProperty("data").GetProperty("types").GetProperty(typeId.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetProperty("familyName").GetString()!;

        JsonElement types = await CallAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Walls", ["familyName"] = familyName.ToUpperInvariant(), ["limit"] = 500 });

        JsonElement[] items = types.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        items.Should().Contain(t => t.GetProperty("element").GetProperty("id").GetInt64() == typeId);
        items.Should().OnlyContain(t => t.GetProperty("familyName").GetString() == familyName);
        types.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.items[].familyName");

        // Compact response: ids only on the items, one dictionary of categories per page, no uniqueId on the type references.
        items.All(t => !t.GetProperty("element").TryGetProperty("uniqueId", out _) && !t.TryGetProperty("category", out _)).Should().BeTrue();
        JsonElement categories = types.GetProperty("data").GetProperty("categories");
        categories.EnumerateObject().Should().ContainSingle();
        categories.EnumerateObject().Single().Value.GetProperty("builtIn").GetString().Should().Be("OST_Walls");
        items.Select(t => t.GetProperty("categoryId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Distinct().Should().Equal(categories.EnumerateObject().Single().Name);
        types.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.categories.*.name");
    }

    [Fact]
    public async Task Unknown_category_is_a_structured_error()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolRoutedAsync("list_types", new Dictionary<string, object?> { ["category"] = "NotACategory" }, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using JsonDocument json = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        json.RootElement.GetProperty("error").GetProperty("code").GetString().Should().BeOneOf("invalid_arguments", "ambiguous_name");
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
