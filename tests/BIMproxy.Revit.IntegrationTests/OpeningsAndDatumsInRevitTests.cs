// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests of <c>create_opening</c>, model lines of <c>draw_detail</c>, reference planes through three points
/// and multi-segment grids with 3D extents on <c>BIMproxy-Test-Building.rvt</c>, undone in <c>finally</c>.
/// </summary>
public sealed class OpeningsAndDatumsInRevitTests
{
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Wall_shaft_vertical_and_face_openings_are_cut_then_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement l01 = levelItems.FirstOrDefault(l => l.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(l01.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long l00Id = LevelId(levelItems, "B L00");
        long l01Id = LevelId(levelItems, "B L01");
        long roofId = LevelId(levelItems, "B Roof");
        JsonElement walls = await dev.Connection.SendRequestAsync(ListTestWallsMethod, Json("{}"), Ct);
        long wall = walls.GetProperty("walls").EnumerateArray().First(w => w.GetProperty("mark").GetString() == "B-L01-W1").GetProperty("id").GetInt64();
        long[] l01Walls = walls.GetProperty("walls").EnumerateArray()
            .Where(w => w.GetProperty("mark").GetString() is "B-L01-W1" or "B-L01-W2" or "B-L01-W3" or "B-L01-W4")
            .Select(w => w.GetProperty("id").GetInt64()).ToArray();
        var undo = new List<string>();

        try
        {
            JsonElement floor = await WriteJsonAsync(client, "create_floor", new() { ["wallIds"] = l01Walls, ["levelId"] = roofId });
            undo.Add(UndoId(floor));
            long floorId = floor.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();

            JsonElement wallOpening = await WriteJsonAsync(client, "create_opening", new() { ["kind"] = "wall", ["hostId"] = wall, ["from"] = 0.5, ["to"] = 1.5, ["bottom"] = 0.2, ["top"] = 2.0 });
            undo.Add(UndoId(wallOpening));
            wallOpening.GetProperty("data").GetProperty("data").GetProperty("host").GetProperty("id").GetInt64().Should().Be(wall);

            JsonElement shaft = await WriteJsonAsync(client, "create_opening", new() { ["kind"] = "shaft", ["bottomLevelId"] = l00Id, ["topLevelId"] = l01Id, ["profile"] = Square(2, 2) });
            undo.Add(UndoId(shaft));
            shaft.GetProperty("data").GetProperty("data").GetProperty("kind").GetString().Should().Be("shaft");

            JsonElement vertical = await WriteJsonAsync(client, "create_opening", new() { ["kind"] = "vertical", ["hostId"] = floorId, ["profile"] = Square(1.5, 3) });
            undo.Add(UndoId(vertical));
            JsonElement byFace = await WriteJsonAsync(client, "create_opening", new() { ["kind"] = "by_face", ["hostId"] = floorId, ["profile"] = Square(3.5, 3) });
            undo.Add(UndoId(byFace));

            // Refusals: outside the wall, a wall used as a floor host, a profile on a wall opening.
            await ExpectRefusalAsync(client, dev, new() { ["kind"] = "wall", ["hostId"] = wall, ["from"] = 0.5, ["to"] = 500, ["top"] = 2.0 }, "along the wall");
            await ExpectRefusalAsync(client, dev, new() { ["kind"] = "vertical", ["hostId"] = wall, ["profile"] = Square(1, 1) }, "not a floor");
            await ExpectRefusalAsync(client, dev, new() { ["kind"] = "wall", ["hostId"] = wall, ["from"] = 0.5, ["to"] = 1, ["top"] = 2.0, ["profile"] = Square(1, 1) }, "do not apply");
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Model_lines_a_three_point_plane_and_a_multi_segment_grid_are_created_then_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Any(l => l.GetProperty("name").GetString() == "B L00"), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long l00Id = LevelId(levelItems, "B L00");
        var undo = new List<string>();

        try
        {
            JsonElement lines = await WriteJsonAsync(client, "draw_detail", new() { ["kind"] = "model_line", ["points"] = new[] { new[] { 30.0, 50.0, 0.0 }, new[] { 34.0, 50.0, 0.0 }, new[] { 34.0, 50.0, 3.0 } } });
            undo.Add(UndoId(lines));
            lines.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(2);
            await ExpectDrawRefusalAsync(client, dev, new() { ["kind"] = "model_line", ["closed"] = true, ["points"] = new[] { new[] { 0.0, 0.0, 0.0 }, new[] { 4.0, 0.0, 0.0 }, new[] { 4.0, 3.0, 0.0 }, new[] { 0.0, 3.0, 1.0 } } }, "not in one plane");

            JsonElement plane = await WriteJsonAsync(client, "create_reference_plane", new()
            {
                ["levelId"] = l00Id,
                ["start"] = new Dictionary<string, object?> { ["x"] = 30.0, ["y"] = 52.0 },
                ["end"] = new Dictionary<string, object?> { ["x"] = 36.0, ["y"] = 52.0 },
                ["third"] = new[] { 30.0, 52.0, 3.0 },
                ["name"] = "BIMproxy three points",
            });
            undo.Add(UndoId(plane));
            plane.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(6, 0.001);

            CallToolResult collinear = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_reference_plane", new()
            {
                ["levelId"] = l00Id,
                ["start"] = new Dictionary<string, object?> { ["x"] = 30.0, ["y"] = 54.0 },
                ["end"] = new Dictionary<string, object?> { ["x"] = 36.0, ["y"] = 54.0 },
                ["third"] = new[] { 40.0, 54.0, 0.0 },
                ["idempotencyKey"] = Key("collinear"),
            }), cancellationToken: Ct);
            collinear.IsError.Should().BeTrue();
            Text(collinear).Should().Contain("on the line");

            JsonElement grid = await WriteJsonAsync(client, "create_grid", new() { ["name"] = "BIMproxy M1", ["points"] = new[] { new[] { 30.0, 40.0 }, new[] { 40.0, 40.0 }, new[] { 46.0, 46.0 } }, ["bottom"] = -1.0, ["top"] = 9.0 });
            undo.Add(UndoId(grid));
            JsonElement[] segments = grid.GetProperty("data").GetProperty("data").GetProperty("segments").EnumerateArray().ToArray();
            segments.Should().HaveCount(2);

            JsonElement listed = await CallJsonAsync(client, "list_grids", new() { ["limit"] = 500 });
            JsonElement[] mine = listed.GetProperty("data").GetProperty("items").EnumerateArray().Where(g => g.GetProperty("name").GetString() == "BIMproxy M1").ToArray();
            mine.Should().HaveCount(2);
            mine.All(g => g.TryGetProperty("multiSegmentId", out JsonElement _)).Should().BeTrue();
            mine[0].GetProperty("bottom").GetDouble().Should().BeApproximately(-1, 0.01);
            mine[0].GetProperty("top").GetDouble().Should().BeApproximately(9, 0.01);

            CallToolResult mixed = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_grid", new()
            {
                ["name"] = "BIMproxy M2",
                ["points"] = new[] { new[] { 0.0, 0.0 }, new[] { 4.0, 0.0 }, new[] { 6.0, 3.0 } },
                ["start"] = new[] { 0.0, 0.0 },
                ["end"] = new[] { 4.0, 0.0 },
                ["idempotencyKey"] = Key("mixed"),
            }), cancellationToken: Ct);
            mixed.IsError.Should().BeTrue();
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    private static double[][] Square(double x, double y) => [[x, y], [x + 1, y], [x + 1, y + 1], [x, y + 1]];

    private static long LevelId(JsonElement[] levels, string name) =>
        levels.Single(l => l.GetProperty("name").GetString() == name).GetProperty("element").GetProperty("id").GetInt64();

    private static async Task ExpectRefusalAsync(McpClient client, ClientSession dev, Dictionary<string, object?> arguments, string text)
    {
        arguments["idempotencyKey"] = Key("refused");
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_opening", arguments), cancellationToken: Ct);
        result.IsError.Should().BeTrue();
        Text(result).Should().Contain(text);
        await RearmAsync(dev);
    }

    private static async Task ExpectDrawRefusalAsync(McpClient client, ClientSession dev, Dictionary<string, object?> arguments, string text)
    {
        arguments["idempotencyKey"] = Key("refused");
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway("draw_detail", arguments), cancellationToken: Ct);
        result.IsError.Should().BeTrue();
        Text(result).Should().Contain(text);
        await RearmAsync(dev);
    }

    private static async Task RearmAsync(ClientSession dev)
    {
        _ = await dev.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "circuitBreaker", Json("{\"action\":\"rearm\"}"), Ct);
    }

    private static async Task UndoAllAsync(McpClient client, List<string> callIds)
    {
        for (int i = callIds.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = callIds[i], ["idempotencyKey"] = Key("undo-" + i) },
                cancellationToken: Ct);
        }
    }
}
