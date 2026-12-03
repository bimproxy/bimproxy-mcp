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
/// End-to-end integration tests for <c>query_elements</c> against Revit 2027 on the BIMproxy test models.
/// </summary>
public sealed class QueryElementsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string TestSharedParameterGuid = "b1a2c3d4-1010-4a5b-8c9d-0e1f2a3b4c5d";

    [Theory]
    [InlineData("OST_Walls")]
    [InlineData("Walls")]
    [InlineData("Murs")]
    public async Task Query_by_category_resolves_across_languages_and_returns_all_three_test_walls(string category)
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] expectedWalls = await ListTestWallsAsync();
        Assert.SkipUnless(expectedWalls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (3 walls W-01..W-03).");
        expectedWalls.Should().HaveCount(3);

        JsonElement response = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { category },
        });

        response.GetProperty("privacy").GetString().Should().Be("protected");
        response.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
        response.GetRawText().Should().NotContain("BIMproxy-Test-");
        response.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        response.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");

        JsonElement data = response.GetProperty("data");
        data.GetProperty("totalCount").GetInt32().Should().Be(3);
        data.TryGetProperty("nextCursor", out _).Should().BeFalse();

        JsonElement[] items = data.GetProperty("items").EnumerateArray().ToArray();
        items.Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .Should().Equal(expectedWalls.Select(w => w.Id).OrderBy(id => id));

        foreach (JsonElement item in items)
        {
            string categoryKey = item.GetProperty("categoryId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
            data.GetProperty("categories").GetProperty(categoryKey).GetProperty("builtIn").GetString().Should().Be("OST_Walls");
            item.TryGetProperty("category", out _).Should().BeFalse("compact response: categories live in data.categories");
            item.GetProperty("element").TryGetProperty("uniqueId", out _).Should().BeFalse("the uniqueId is opt-in");
            item.GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
            string typeKey = item.GetProperty("typeId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
            string levelKey = item.GetProperty("levelId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
            item.TryGetProperty("type", out _).Should().BeFalse("compact response: names live in data.types");
            item.TryGetProperty("level", out _).Should().BeFalse("compact response: names live in data.levels");
            data.GetProperty("types").GetProperty(typeKey).GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
            data.GetProperty("types").GetProperty(typeKey).GetProperty("familyName").GetString().Should().NotBeNullOrWhiteSpace();
            data.GetProperty("levels").GetProperty(levelKey).GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
            item.TryGetProperty("boundingBox", out _).Should().BeFalse("not in default fields");
            item.TryGetProperty("location", out _).Should().BeFalse("not in default fields");
            item.TryGetProperty("parameters", out _).Should().BeFalse("not in default fields");
        }
    }

    [Fact]
    public async Task Query_by_level_and_by_class_filters_accurately()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (3 walls W-01..W-03).");
        long w01 = walls.Single(w => w.Mark == "W-01").Id;
        long w02 = walls.Single(w => w.Mark == "W-02").Id;
        long w03 = walls.Single(w => w.Mark == "W-03").Id;

        JsonElement levelsResp = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levels = levelsResp.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        long l00Id = levels.Single(l => l.GetProperty("name").GetString() == TestModelNames.Level00).GetProperty("element").GetProperty("id").GetInt64();
        long l01Id = levels.Single(l => l.GetProperty("name").GetString() == TestModelNames.Level01).GetProperty("element").GetProperty("id").GetInt64();

        JsonElement onL00 = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["classes"] = new[] { "Wall" },
            ["levelId"] = l00Id,
            ["fields"] = Array.Empty<string>(),
        });
        onL00.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .Should().Equal(new[] { w01, w02 }.OrderBy(id => id));

        JsonElement onL01 = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["classes"] = new[] { "Wall" },
            ["levelId"] = l01Id,
            ["fields"] = Array.Empty<string>(),
        });
        onL01.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .Should().Equal(w03);

        // Room class uses SpatialElement quick filter + Room runtime subtype check (must not throw).
        JsonElement rooms = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["classes"] = new[] { "Room" },
        });
        rooms.GetProperty("data").GetProperty("items").GetArrayLength().Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task Query_by_parameter_filters_double_si_and_text_contains_and_shared_guid()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (3 walls W-01..W-03).");
        long w01 = walls.Single(w => w.Mark == "W-01").Id;
        long w02 = walls.Single(w => w.Mark == "W-02").Id;
        long w03 = walls.Single(w => w.Mark == "W-03").Id;

        // WALL_BASE_OFFSET > 0 m -> W-01 (0.25 m) and W-03 (0.15 m), NOT W-02 (0.0 m).
        JsonElement offsetGt0 = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["parameterFilters"] = new object[]
            {
                new Dictionary<string, object?> { ["parameter"] = "WALL_BASE_OFFSET", ["op"] = "gt", ["value"] = 0 },
            },
            ["fields"] = new[] { "WALL_BASE_OFFSET", "ALL_MODEL_MARK" },
        });
        JsonElement[] gtItems = offsetGt0.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        gtItems.Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .Should().Equal(new[] { w01, w03 }.OrderBy(id => id));
        gtItems[0].GetProperty("parameters").GetArrayLength().Should().Be(2);

        // WALL_BASE_OFFSET eq 0.25 m -> only W-01.
        JsonElement offsetEq = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["parameterFilters"] = new object[]
            {
                new Dictionary<string, object?> { ["parameter"] = "WALL_BASE_OFFSET", ["op"] = "eq", ["value"] = 0.25 },
            },
        });
        offsetEq.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .Should().Equal(w01);

        // Text contains on ALL_MODEL_INSTANCE_COMMENTS -> W-02 (its comment is TestModelNames.Wall2Comment).
        JsonElement textContains = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["parameterFilters"] = new object[]
            {
                new Dictionary<string, object?> { ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["op"] = "contains", ["value"] = "wall 2" },
            },
        });
        textContains.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .Should().Equal(w02);

        // Shared parameter by GUID with startsWith -> all 3 walls, combined with eq "SP-WALL-03" -> W-03.
        JsonElement sharedEq = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["parameterFilters"] = new object[]
            {
                new Dictionary<string, object?> { ["parameter"] = TestSharedParameterGuid, ["op"] = "eq", ["value"] = "SP-WALL-03" },
            },
            ["fields"] = new[] { TestSharedParameterGuid },
        });
        JsonElement[] sharedItems = sharedEq.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        sharedItems.Should().HaveCount(1);
        sharedItems[0].GetProperty("element").GetProperty("id").GetInt64().Should().Be(w03);
        sharedItems[0].GetProperty("parameters")[0].GetProperty("value").GetString().Should().Be("SP-WALL-03");
    }

    [Fact]
    public async Task Query_by_bounding_box_and_fields_selection_returns_project_coordinates()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (3 walls W-01..W-03).");
        long w01 = walls.Single(w => w.Mark == "W-01").Id;
        long w03 = walls.Single(w => w.Mark == "W-03").Id;

        // Read W-01 boundingBox + location to account for Basic (offset 0) or Offset (offset 10 m) test models.
        JsonElement allWalls = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["fields"] = new[] { "name", "category", "type", "level", "boundingBox", "location", "ALL_MODEL_MARK" },
        });
        JsonElement w01Item = allWalls.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("element").GetProperty("id").GetInt64() == w01);

        double[] w01Min = w01Item.GetProperty("boundingBox").GetProperty("min").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        double[] w01Max = w01Item.GetProperty("boundingBox").GetProperty("max").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        w01Min.Should().HaveCount(3);
        w01Max.Should().HaveCount(3);
        (w01Max[0] - w01Min[0]).Should().BeApproximately(6.0, 0.5);
        w01Item.GetProperty("location").GetProperty("kind").GetString().Should().Be("curve");
        w01Item.GetProperty("location").GetProperty("length").GetDouble().Should().BeApproximately(6.0, 0.01);

        // Intersects box tightly enclosing only the middle of W-01 (x: 1..4, y: -1..1, z around W-01).
        JsonElement intersects = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["boundingBox"] = new Dictionary<string, object?>
            {
                ["min"] = new[] { w01Min[0] + 1.0, w01Min[1] - 0.5, w01Min[2] - 0.5 },
                ["max"] = new[] { w01Max[0] - 2.0, w01Max[1] + 0.5, w01Max[2] + 0.5 },
                ["mode"] = "intersects",
            },
            ["fields"] = Array.Empty<string>(),
        });
        intersects.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .Should().Equal(w01);

        // Inside box fully enclosing W-01 (padded by 0.5 m) must contain W-01 and exclude W-03 (at y=4, higher level).
        JsonElement inside = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["boundingBox"] = new Dictionary<string, object?>
            {
                ["min"] = new[] { w01Min[0] - 0.5, w01Min[1] - 0.5, w01Min[2] - 0.5 },
                ["max"] = new[] { w01Max[0] + 0.5, w01Max[1] + 0.5, w01Max[2] + 0.5 },
                ["mode"] = "inside",
            },
            ["fields"] = Array.Empty<string>(),
        });
        long[] insideIds = inside.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .ToArray();
        insideIds.Should().Contain(w01);
        insideIds.Should().NotContain(w03);
    }

    [Fact]
    public async Task Query_by_view_family_type_and_include_types_work()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (3 walls W-01..W-03).");

        // Find floor plan view for L00.
        JsonElement viewsResp = await CallAsync(client, "list_views", new Dictionary<string, object?>
        {
            ["viewType"] = "FloorPlan",
        });
        long floorPlanId = viewsResp.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

        JsonElement inView = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["viewId"] = floorPlanId,
            ["categories"] = new[] { "OST_Walls" },
        });
        inView.GetProperty("data").GetProperty("items").GetArrayLength().Should().BeGreaterThan(0);

        // Read familyName and typeName from the first wall and query by them.
        JsonElement firstWall = inView.GetProperty("data").GetProperty("items")[0];
        JsonElement firstType = inView.GetProperty("data").GetProperty("types")
            .GetProperty(firstWall.GetProperty("typeId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
        string familyName = firstType.GetProperty("familyName").GetString()!;
        string typeName = firstType.GetProperty("name").GetString()!;

        JsonElement byFamilyAndType = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["familyName"] = familyName,
            ["typeName"] = typeName,
        });
        byFamilyAndType.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(3);

        // includeTypes with WallType class returns WallType elements marked isElementType: true.
        JsonElement wallTypes = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["classes"] = new[] { "WallType" },
            ["includeTypes"] = true,
            ["limit"] = 20,
        });
        JsonElement[] typeItems = wallTypes.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        typeItems.Should().NotBeEmpty();
        typeItems.Should().OnlyContain(t => t.GetProperty("isElementType").GetBoolean());
    }

    [Fact]
    public async Task Pagination_visits_all_elements_of_the_model_in_strictly_ascending_id_order()
    {
        await using McpClient client = await StartServerAsync();
        var ids = new List<long>();
        string? cursor = null;
        int pages = 0;

        do
        {
            var args = new Dictionary<string, object?>
            {
                ["limit"] = 100,
                ["fields"] = Array.Empty<string>(),
            };
            if (cursor is not null)
            {
                args["cursor"] = cursor;
            }

            JsonElement data = (await CallAsync(client, "query_elements", args)).GetProperty("data");
            foreach (JsonElement item in data.GetProperty("items").EnumerateArray())
            {
                ids.Add(item.GetProperty("element").GetProperty("id").GetInt64());
            }

            cursor = data.TryGetProperty("nextCursor", out JsonElement next) ? next.GetString() : null;
            pages++;
        }
        while (cursor is not null && pages < 200);

        cursor.Should().BeNull("full pagination over the test model must complete");
        pages.Should().BeGreaterThan(1, "the test model has more than 100 non-type elements");
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task Unknown_and_ambiguous_names_return_structured_errors()
    {
        await using McpClient client = await StartServerAsync();

        // Unknown category -> invalid_arguments with suggestions.
        CallToolResult badCategory = await client.CallToolRoutedAsync("query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Wallz" },
        }, cancellationToken: TestContext.Current.CancellationToken);
        badCategory.IsError.Should().BeTrue();
        using (JsonDocument errDoc = JsonDocument.Parse(badCategory.Content.OfType<TextContentBlock>().Single().Text))
        {
            JsonElement err = errDoc.RootElement.GetProperty("error");
            err.GetProperty("code").GetString().Should().Be("invalid_arguments");
            err.GetProperty("details").GetProperty("suggestions").GetString().Should().Contain("OST_Walls");
        }

        // Ambiguous parameter name without category scope ("Comments" matches multiple built-in parameters).
        CallToolResult ambiguousParam = await client.CallToolRoutedAsync("query_elements", new Dictionary<string, object?>
        {
            ["parameterFilters"] = new object[]
            {
                new Dictionary<string, object?> { ["parameter"] = "Comments", ["op"] = "hasValue" },
            },
        }, cancellationToken: TestContext.Current.CancellationToken);
        ambiguousParam.IsError.Should().BeTrue();
        using (JsonDocument errDoc = JsonDocument.Parse(ambiguousParam.Content.OfType<TextContentBlock>().Single().Text))
        {
            JsonElement err = errDoc.RootElement.GetProperty("error");
            err.GetProperty("code").GetString().Should().Be("ambiguous_name");
            err.GetProperty("details").GetProperty("candidates").GetString().Should().Contain("ALL_MODEL_INSTANCE_COMMENTS");
        }
    }

    private static async Task<(long Id, string UniqueId, string Mark)[]> ListTestWallsAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        using ClientSession devSession = await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        using JsonDocument emptyParams = JsonDocument.Parse("{}");
        JsonElement result = await devSession.Connection.SendRequestAsync(ListTestWallsMethod, emptyParams.RootElement, TestContext.Current.CancellationToken);
        return result.GetProperty("walls")
            .EnumerateArray()
            .Select(w => (
                w.GetProperty("id").GetInt64(),
                w.GetProperty("uniqueId").GetString()!,
                w.GetProperty("mark").GetString()!))
            .ToArray();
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
