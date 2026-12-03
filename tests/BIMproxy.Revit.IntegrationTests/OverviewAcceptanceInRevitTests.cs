// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end acceptance test on <c>BIMproxy-Test-Building.rvt</c> through the real MCP stdio server:
/// runs the exact tool calls an AI makes for "Give me an overview of the project and list the walls of level 1",
/// verifies technical parameters stay readable, canary values never leak, alias search works on rooms,
/// overview stays under 3 KB, and every warm call finishes under 2 s.
/// </summary>
public sealed class OverviewAcceptanceInRevitTests
{
    private const int MaxOverviewBytes = 3 * 1024;
    private const long MaxWarmDurationMs = 2000;

    private static readonly string[] Canaries =
    [
        "Canary Client SA",
        "Canary Tower",
        "1 rue du Canari 75001 Paris",
        "Jean Canari",
        "Canary",
        "Canari",
        "jean.canari@example.com",
        "BIMproxy-Test-",
        ".rvt",
    ];

    [Fact]
    public async Task Building_model_acceptance_scenario_is_accurate_compact_anonymized_and_fast()
    {
        await using McpClient client = await StartServerAsync();

        // Warm-up call + model check: skips cleanly when Revit is running Levels or Offset instead of Building.
        (JsonElement warmupOverview, _) = await CallAsync(client, "get_model_overview", new Dictionary<string, object?>());
        string[] warmupLevelNames = warmupOverview.GetProperty("data").GetProperty("levels").GetProperty("items")
            .EnumerateArray()
            .Select(l => l.GetProperty("name").GetString()!)
            .ToArray();
        Assert.SkipUnless(
            warmupLevelNames.SequenceEqual(["B L00", "B L01", "B Roof"]),
            "The overview acceptance test requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");

        var transcript = new List<(string Step, string Tool, long DurationMs, int Bytes, string RawJson)>();

        // 1. get_model_overview (warm): levels 3, 12 walls, 2 floors, 6 rooms, 1 sheet, 1 loaded link, < 3 KB, < 2 s.
        (JsonElement overview, string rawOverview, long overviewMs) = await TimedCallAsync(
            client,
            "get_model_overview",
            new Dictionary<string, object?>());
        int overviewBytes = Encoding.UTF8.GetByteCount(rawOverview);
        transcript.Add(("1. Model overview", "get_model_overview", overviewMs, overviewBytes, rawOverview));

        AssertNoCanary(rawOverview, "get_model_overview");
        overviewBytes.Should().BeLessThan(MaxOverviewBytes, "overview must stay under 3 KB (was {0} bytes)", overviewBytes);
        overviewMs.Should().BeLessThan(MaxWarmDurationMs, "get_model_overview must stay under 2 s (was {0} ms)", overviewMs);
        overview.GetProperty("privacy").GetString().Should().Be("protected");
        overview.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");

        JsonElement overviewData = overview.GetProperty("data");
        JsonElement levels = overviewData.GetProperty("levels");
        levels.GetProperty("count").GetInt32().Should().Be(3);
        JsonElement[] levelItems = levels.GetProperty("items").EnumerateArray().ToArray();
        levelItems.Select(l => l.GetProperty("name").GetString()).Should().Equal("B L00", "B L01", "B Roof");
        levelItems.Select(l => l.GetProperty("elevation").GetDouble()).Should().Equal(0.0, 3.2, 6.4);
        long l01LevelId = levelItems.Single(l => l.GetProperty("name").GetString() == "B L01")
            .GetProperty("element").GetProperty("id").GetInt64();

        Dictionary<string, int> counts = overviewData.GetProperty("elementCounts").EnumerateArray()
            .ToDictionary(
                c => c.GetProperty("category").GetProperty("builtIn").GetString()!,
                c => c.GetProperty("count").GetInt32(),
                StringComparer.Ordinal);
        counts["OST_Walls"].Should().Be(12);
        counts["OST_Floors"].Should().Be(2);
        counts["OST_Rooms"].Should().Be(6);

        overviewData.GetProperty("sheets").GetInt32().Should().Be(1);
        overviewData.GetProperty("links").GetProperty("revit").GetProperty("loaded").GetInt32().Should().Be(1);
        overviewData.GetProperty("links").GetProperty("revit").GetProperty("notLoaded").GetInt32().Should().Be(0);

        // 2. query_elements: walls of level B L01 by levelId from the overview -> exactly 6 walls with type name and level.
        (JsonElement l01Walls, string rawL01Walls, long l01WallsMs) = await TimedCallAsync(
            client,
            "query_elements",
            new Dictionary<string, object?>
            {
                ["categories"] = new[] { "OST_Walls" },
                ["levelId"] = l01LevelId,
            });
        int l01WallsBytes = Encoding.UTF8.GetByteCount(rawL01Walls);
        transcript.Add(("2. Walls of level B L01", "query_elements", l01WallsMs, l01WallsBytes, rawL01Walls));

        AssertNoCanary(rawL01Walls, "query_elements (walls of B L01)");
        l01WallsMs.Should().BeLessThan(MaxWarmDurationMs, "query_elements walls must stay under 2 s (was {0} ms)", l01WallsMs);
        l01Walls.GetProperty("privacy").GetString().Should().Be("protected");

        JsonElement l01WallsData = l01Walls.GetProperty("data");
        l01WallsData.GetProperty("totalCount").GetInt32().Should().Be(6);
        JsonElement[] wallItems = l01WallsData.GetProperty("items").EnumerateArray().ToArray();
        wallItems.Should().HaveCount(6);
        foreach (JsonElement wall in wallItems)
        {
            l01WallsData.GetProperty("categories").GetProperty(wall.GetProperty("categoryId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture))
                .GetProperty("builtIn").GetString().Should().Be("OST_Walls");
            l01WallsData.GetProperty("types").GetProperty(wall.GetProperty("typeId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture))
                .GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
            wall.GetProperty("levelId").GetInt64().Should().Be(l01LevelId);
        }

        // Locate the fire-rated wall on B L01 via parameter filter (no dev backdoor needed).
        (JsonElement ratedWallQuery, string rawRatedWallQuery, long ratedWallQueryMs) = await TimedCallAsync(
            client,
            "query_elements",
            new Dictionary<string, object?>
            {
                ["categories"] = new[] { "OST_Walls" },
                ["levelId"] = l01LevelId,
                ["parameterFilters"] = new object[]
                {
                    new Dictionary<string, object?> { ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["op"] = "hasValue" },
                },
                ["fields"] = new[] { "name", "type", "level", "ALL_MODEL_MARK" },
            });
        AssertNoCanary(rawRatedWallQuery, "query_elements (fire-rated wall lookup)");
        ratedWallQueryMs.Should().BeLessThan(MaxWarmDurationMs);
        JsonElement[] ratedWalls = ratedWallQuery.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        ratedWalls.Should().ContainSingle();
        long fireRatedWallId = ratedWalls[0].GetProperty("element").GetProperty("id").GetInt64();

        // 3. get_parameters on the wall with the fire rating: technical text "Fire rating EI 60" stays readable as is.
        (JsonElement wallParams, string rawWallParams, long wallParamsMs) = await TimedCallAsync(
            client,
            "get_parameters",
            new Dictionary<string, object?>
            {
                ["id"] = fireRatedWallId,
                ["parameters"] = new[] { "ALL_MODEL_MARK", "ALL_MODEL_INSTANCE_COMMENTS", "WALL_BASE_CONSTRAINT" },
            });
        int wallParamsBytes = Encoding.UTF8.GetByteCount(rawWallParams);
        transcript.Add(("3. Fire-rated wall parameters", "get_parameters", wallParamsMs, wallParamsBytes, rawWallParams));

        AssertNoCanary(rawWallParams, "get_parameters (fire-rated wall)");
        wallParamsMs.Should().BeLessThan(MaxWarmDurationMs, "get_parameters must stay under 2 s (was {0} ms)", wallParamsMs);
        JsonElement[] paramItems = wallParams.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement commentsParam = paramItems.Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "ALL_MODEL_INSTANCE_COMMENTS");
        commentsParam.GetProperty("value").GetString().Should().Be("Fire rating EI 60");
        JsonElement baseConstraintParam = paramItems.Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "WALL_BASE_CONSTRAINT");
        baseConstraintParam.GetProperty("displayValue").GetString().Should().Be("B L01");

        // 4. query_elements rooms: 6 rooms, canary project name becomes PROJECT_n, canary e-mail becomes EMAIL_n or masked.
        (JsonElement allRooms, string rawAllRooms, long allRoomsMs) = await TimedCallAsync(
            client,
            "query_elements",
            new Dictionary<string, object?>
            {
                ["categories"] = new[] { "OST_Rooms" },
                ["fields"] = new[] { "name", "level", "ROOM_NAME", "ROOM_NUMBER", "ALL_MODEL_INSTANCE_COMMENTS" },
            });
        int allRoomsBytes = Encoding.UTF8.GetByteCount(rawAllRooms);
        transcript.Add(("4. All rooms (anonymized)", "query_elements", allRoomsMs, allRoomsBytes, rawAllRooms));

        AssertNoCanary(rawAllRooms, "query_elements (all rooms)");
        allRoomsMs.Should().BeLessThan(MaxWarmDurationMs, "query_elements rooms must stay under 2 s (was {0} ms)", allRoomsMs);
        JsonElement[] roomItems = allRooms.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        roomItems.Should().HaveCount(6);

        JsonElement canaryNameRoom = roomItems.Single(r => GetParamString(r, "ROOM_NUMBER") == "102");
        string anonymizedRoomName = GetParamString(canaryNameRoom, "ROOM_NAME");
        Match projectAliasMatch = Regex.Match(anonymizedRoomName, @"^Room (PROJECT_[0-9]+)$");
        projectAliasMatch.Success.Should().BeTrue("room 102 name should carry the project alias, got '{0}'", anonymizedRoomName);
        string projectAlias = projectAliasMatch.Groups[1].Value;

        JsonElement canaryEmailRoom = roomItems.Single(r => GetParamString(r, "ROOM_NUMBER") == "003");
        string anonymizedEmailComment = GetParamString(canaryEmailRoom, "ALL_MODEL_INSTANCE_COMMENTS");
        bool isEmailAliasOrMasked = Regex.IsMatch(anonymizedEmailComment, @"^EMAIL_[0-9]+$")
            || anonymizedEmailComment.StartsWith("[MASKED:", StringComparison.Ordinal);
        isEmailAliasOrMasked.Should().BeTrue("room 003 e-mail comment must be an EMAIL_n alias or masked, got '{0}'", anonymizedEmailComment);

        // 5. query_elements rooms with 'contains' the project alias: finds Room Canary Tower and keeps the alias in output.
        (JsonElement roomByAlias, string rawRoomByAlias, long roomByAliasMs) = await TimedCallAsync(
            client,
            "query_elements",
            new Dictionary<string, object?>
            {
                ["categories"] = new[] { "OST_Rooms" },
                ["parameterFilters"] = new object[]
                {
                    new Dictionary<string, object?> { ["parameter"] = "ROOM_NAME", ["op"] = "contains", ["value"] = projectAlias },
                },
                ["fields"] = new[] { "name", "level", "ROOM_NAME", "ROOM_NUMBER" },
            });
        int roomByAliasBytes = Encoding.UTF8.GetByteCount(rawRoomByAlias);
        transcript.Add(("5. Rooms matching project alias", "query_elements", roomByAliasMs, roomByAliasBytes, rawRoomByAlias));

        AssertNoCanary(rawRoomByAlias, "query_elements (room by project alias)");
        roomByAliasMs.Should().BeLessThan(MaxWarmDurationMs, "query_elements rooms by alias must stay under 2 s (was {0} ms)", roomByAliasMs);
        JsonElement[] matchedRooms = roomByAlias.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        matchedRooms.Should().ContainSingle();
        GetParamString(matchedRooms[0], "ROOM_NUMBER").Should().Be("102");
        GetParamString(matchedRooms[0], "ROOM_NAME").Should().Be("Room " + projectAlias);

        // Optional transcript dump for acceptance report generation (contains only anonymized MCP responses).
        string? dumpPath = Environment.GetEnvironmentVariable("BIMPROXY_ACCEPTANCE_DUMP");
        if (!string.IsNullOrWhiteSpace(dumpPath))
        {
            var sb = new StringBuilder();
            foreach ((string step, string tool, long durationMs, int bytes, string raw) in transcript)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "=== {0} | {1} | {2} ms | {3} bytes ===", step, tool, durationMs, bytes));
                sb.AppendLine(raw);
                sb.AppendLine();
            }

            File.WriteAllText(dumpPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private static string GetParamString(JsonElement item, string builtInId)
    {
        JsonElement param = item.GetProperty("parameters").EnumerateArray()
            .Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == builtInId);
        return param.GetProperty("value").GetString() ?? string.Empty;
    }

    private static void AssertNoCanary(string rawJson, string step)
    {
        foreach (string canary in Canaries)
        {
            rawJson.Should().NotContainEquivalentOf(canary, "{0} must never leak canary '{1}'", step, canary);
        }
    }

    private static async Task<(JsonElement Json, string Raw, long DurationMs)> TimedCallAsync(
        McpClient client,
        string tool,
        Dictionary<string, object?> arguments)
    {
        var clock = Stopwatch.StartNew();
        (JsonElement json, string raw) = await CallAsync(client, tool, arguments);
        clock.Stop();
        return (json, raw, clock.ElapsedMilliseconds);
    }

    private static async Task<(JsonElement Json, string Raw)> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return (document.RootElement.Clone(), text);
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
