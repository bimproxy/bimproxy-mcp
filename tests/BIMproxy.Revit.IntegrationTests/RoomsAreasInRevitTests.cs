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
/// Revit 2027 integration tests for rooms, areas and spaces on <c>BIMproxy-Test-Building.rvt</c>: boundaries of a room, finish
/// estimate, <c>NewRooms2</c> after deleting a room, an area plan with boundary lines and an area, and spaces when the template allows
/// them. Everything is undone back to the start. Names are read from the (French) model, never hardcoded.
/// </summary>
public sealed class RoomsAreasInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Boundaries_finishes_new_rooms_area_plan_and_spaces_are_undone_to_the_start()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallAsync(client, "list_levels", new());
        JsonElement level = levels.GetProperty("data").GetProperty("items").EnumerateArray()
            .FirstOrDefault(l => l.GetProperty("name").GetString() == "B L00");
        Assert.SkipUnless(level.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long levelId = level.GetProperty("element").GetProperty("id").GetInt64();
        JsonElement finishes = await ReadAsync(client, "compute_room_finishes", new() { ["levelId"] = levelId, ["limit"] = 500 });
        JsonElement[] rooms = finishes.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(rooms.Length > 0, "Requires placed rooms on B L00.");
        await SaveAsync(dev);

        int roomsStart = await CountAsync(client, "OST_Rooms");
        int areasStart = await CountAsync(client, "OST_Areas");
        var pending = new List<JsonElement>();
        var refusedUndos = new List<string>();

        try
        {
            // 1. Boundaries of a room: a closed loop whose polygon area is close to the area of the room.
            JsonElement room = rooms.OrderByDescending(r => r.GetProperty("floorAreaM2").GetDouble()).First();
            long roomId = room.GetProperty("element").GetProperty("id").GetInt64();
            JsonElement boundaries = await ReadAsync(client, "get_room_boundaries", new() { ["ids"] = new[] { roomId } });
            JsonElement item = boundaries.GetProperty("data").GetProperty("items")[0];
            JsonElement loop = item.GetProperty("loops")[0];
            JsonElement[] points = loop.GetProperty("points").EnumerateArray().ToArray();
            points.Length.Should().BeGreaterThan(3);
            Distance(points[0], points[^1]).Should().BeLessThan(0.001, "a loop is closed");
            loop.GetProperty("segments").GetArrayLength().Should().BeGreaterThan(2);
            double polygon = Math.Abs(ShoelaceArea(points));
            double roomArea = item.GetProperty("areaM2").GetDouble();
            polygon.Should().BeApproximately(roomArea, (roomArea * 0.05) + 0.2);
            item.GetProperty("perimeterM").GetDouble().Should().BeGreaterThan(0);

            JsonElement centre = await ReadAsync(client, "get_room_boundaries", new() { ["ids"] = new[] { roomId }, ["location"] = "centre", ["includeOpenings"] = false });
            centre.GetProperty("data").GetProperty("items")[0].GetProperty("openings").GetArrayLength().Should().Be(0);

            // 2. The finish estimate is positive and labelled.
            finishes.GetProperty("data").GetProperty("isEstimate").GetBoolean().Should().BeTrue();
            finishes.GetProperty("data").GetProperty("totalNetWallAreaM2").GetDouble().Should().BeGreaterThan(0);
            finishes.GetProperty("data").GetProperty("byWallType").GetArrayLength().Should().BeGreaterThan(0);
            finishes.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(rooms.Length);

            // 3. Four free-standing walls make a new closed area far from the building: NewRooms2 places exactly one room there.
            // No existing room is touched: the walls and the room are undone at the end.
            JsonElement anyWall = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1 });
            long wallTypeId = anyWall.GetProperty("data").GetProperty("items")[0].GetProperty("typeId").GetInt64();
            JsonElement walls = await CallAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 800.0, 800.0 }, new[] { 804.0, 800.0 }, new[] { 804.0, 803.0 }, new[] { 800.0, 803.0 } },
                ["closed"] = true,
                ["typeId"] = wallTypeId,
                ["baseLevelId"] = levelId,
                ["height"] = 3.0,
                ["idempotencyKey"] = Key("walls"),
            });
            pending.Add(walls);
            JsonElement dry = await WriteAsync(client, "create_rooms_in_closed_areas", new() { ["levelId"] = levelId, ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            JsonElement recreated = await WriteAsync(client, "create_rooms_in_closed_areas", new() { ["levelId"] = levelId });
            pending.Add(recreated);
            recreated.GetProperty("data").GetProperty("data").GetProperty("rooms").GetArrayLength().Should().Be(1, recreated.GetRawText());
            (await CountAsync(client, "OST_Rooms")).Should().Be(roomsStart + 1);

            // 4. An area plan with boundary lines and one area.
            JsonElement areas = await ReadAsync(client, "list_areas", new());
            JsonElement[] schemes = areas.GetProperty("data").GetProperty("schemes").EnumerateArray().ToArray();
            if (schemes.Length > 0)
            {
                long schemeId = schemes[0].GetProperty("element").GetProperty("id").GetInt64();
                JsonElement plan = await WriteAsync(client, "manage_areas", new() { ["operation"] = "create_area_plan", ["areaSchemeId"] = schemeId, ["levelId"] = levelId });
                pending.Add(plan);
                long planId = plan.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("id").GetInt64();
                JsonElement boundary = await WriteAsync(client, "manage_areas", new()
                {
                    ["operation"] = "create_boundary",
                    ["viewId"] = planId,
                    ["points"] = new[] { new[] { 200.0, 200.0 }, new[] { 204.0, 200.0 }, new[] { 204.0, 203.0 }, new[] { 200.0, 203.0 } },
                    ["closed"] = true,
                });
                pending.Add(boundary);
                boundary.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(4);
                JsonElement area = await WriteAsync(client, "manage_areas", new() { ["operation"] = "create_area", ["viewId"] = planId, ["point"] = new[] { 202.0, 201.5 } });
                pending.Add(area);
                area.GetProperty("data").GetProperty("data").GetProperty("areas")[0].GetProperty("areaM2").GetDouble().Should().BeApproximately(12, 0.1);
                long areaId = area.GetProperty("data").GetProperty("data").GetProperty("areas")[0].GetProperty("element").GetProperty("id").GetInt64();
                (await CountAsync(client, "OST_Areas")).Should().Be(areasStart + 1);
                JsonElement tag = await WriteAsync(client, "manage_areas", new() { ["operation"] = "tag", ["viewId"] = planId, ["areaIds"] = new[] { areaId } });
                pending.Add(tag);
                JsonElement listed = await ReadAsync(client, "list_areas", new() { ["levelId"] = levelId });
                listed.GetProperty("data").GetProperty("areaPlans").EnumerateArray()
                    .Should().Contain(p => p.GetProperty("element").GetProperty("id").GetInt64() == planId);
            }

            // 5. Spaces, when the template allows them: otherwise the refusal is clean (an error, not a crash).
            CallToolResult space = await client.CallToolRoutedAsync(
                "run_write_tool",
                Gateway("manage_spaces", new() { ["operation"] = "create", ["levelId"] = levelId, ["allClosedAreas"] = true, ["idempotencyKey"] = Key("spaces") }),
                cancellationToken: Ct);
            if (space.IsError != true)
            {
                using JsonDocument spaceDoc = JsonDocument.Parse(Text(space));
                pending.Add(spaceDoc.RootElement.Clone());
                JsonElement listedSpaces = await ReadAsync(client, "list_spaces", new() { ["levelId"] = levelId });
                listedSpaces.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(0);
            }
            else
            {
                Text(space).Should().Contain("MEP");
            }
        }
        finally
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                if (UndoId(pending[i]) is { } undoCallId)
                {
                    CallToolResult undone = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = undoCallId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
                    if (undone.IsError == true)
                    {
                        refusedUndos.Add(Text(undone));
                    }
                }
            }

            await SaveAsync(dev);
        }

        refusedUndos.Should().BeEmpty("every undo of the test must succeed");

        (await CountAsync(client, "OST_Rooms")).Should().Be(roomsStart);
        (await CountAsync(client, "OST_Areas")).Should().Be(areasStart);
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static double Distance(JsonElement a, JsonElement b) =>
        Math.Sqrt(Math.Pow(a[0].GetDouble() - b[0].GetDouble(), 2) + Math.Pow(a[1].GetDouble() - b[1].GetDouble(), 2));

    private static double ShoelaceArea(JsonElement[] points)
    {
        double sum = 0;
        for (int i = 0; i < points.Length - 1; i++)
        {
            sum += (points[i][0].GetDouble() * points[i + 1][1].GetDouble()) - (points[i + 1][0].GetDouble() * points[i][1].GetDouble());
        }

        return sum / 2;
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string? UndoId(JsonElement write) =>
        write.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("undo", out JsonElement undo) && undo.ValueKind == JsonValueKind.Object && undo.TryGetProperty("callId", out JsonElement callId) ? callId.GetString() : null;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await CallAsync(client, "run_write_tool", Gateway(tool, arguments));
    }

    private static Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_tool", Gateway(tool, arguments));

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { category }, ["limit"] = 1 });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, Ct);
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
        return McpClient.CreateAsync(transport, cancellationToken: Ct);
    }
}
