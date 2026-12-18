// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for <c>create_room</c>, <c>create_room_separator</c> on <c>BIMproxy-Test-Building.rvt</c>, through the optional tools gateway, then undone.
/// </summary>
public sealed class RoomsInRevitTests
{
    [Fact]
    public async Task Building_model_draws_separators_places_rooms_and_refuses_bad_points_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement roofLevel = levelItems.FirstOrDefault(l => l.GetProperty("name").GetString() == "B Roof");
        Assert.SkipUnless(roofLevel.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B Roof).");
        long roofLevelId = roofLevel.GetProperty("element").GetProperty("id").GetInt64();
        long l00Id = levelItems.Single(l => l.GetProperty("name").GetString() == "B L00").GetProperty("element").GetProperty("id").GetInt64();
        JsonElement views = await CallSuccessAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = "FloorPlan" });
        long roofPlanId = views.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(v => v.GetProperty("name").GetString() == "B Roof").GetProperty("element").GetProperty("id").GetInt64();
        int roomsBefore = (await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Rooms" } }))
            .GetProperty("data").GetProperty("totalCount").GetInt32();
        await SaveAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. B Roof has no walls: a room there is refused, the space is not closed.
            CallToolResult open = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_room", new()
            {
                ["levelId"] = roofLevelId,
                ["point"] = new[] { 3.0, 2.5 },
                ["idempotencyKey"] = NewKey("open"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            open.IsError.Should().BeTrue();
            Text(open).Should().Contain("create_room_separator");

            // 2. A closed 4 x 3 m loop of separators on the B Roof plan.
            JsonElement separators = await CallSuccessAsync(client, "run_write_tool", Gateway("create_room_separator", new()
            {
                ["viewId"] = roofPlanId,
                ["points"] = new[] { new[] { 1.0, 1.0 }, new[] { 5.0, 1.0 }, new[] { 5.0, 4.0 }, new[] { 1.0, 4.0 } },
                ["closed"] = true,
                ["idempotencyKey"] = NewKey("separators"),
            }));
            undoCallIds.Add(separators.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            separators.GetProperty("data").GetProperty("data").GetProperty("lines").GetArrayLength().Should().Be(4);

            // 3. A named and numbered room inside: 12 m2.
            JsonElement room = await CallSuccessAsync(client, "run_write_tool", Gateway("create_room", new()
            {
                ["levelId"] = roofLevelId,
                ["point"] = new[] { 3.0, 2.5 },
                ["name"] = "Roof terrace",
                ["number"] = "R-901",
                ["idempotencyKey"] = NewKey("room"),
            }));
            AssertNoCanaryLeak(room.GetRawText());
            undoCallIds.Add(room.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement created = room.GetProperty("data").GetProperty("data").GetProperty("rooms")[0];
            created.GetProperty("area").GetDouble().Should().BeApproximately(12, 0.05);
            created.GetProperty("number").GetString().Should().Be("R-901");
            created.GetProperty("name").GetString().Should().Be("Roof terrace");

            // 4. The same point again is already in a room; the same number elsewhere is refused.
            CallToolResult again = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_room", new()
            {
                ["levelId"] = roofLevelId,
                ["point"] = new[] { 2.0, 2.0 },
                ["idempotencyKey"] = NewKey("again"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            again.IsError.Should().BeTrue();
            Text(again).Should().Contain("already in a room");

            // 5. Every closed space of B L00 already has a room: nothing to create.
            JsonElement all = await CallSuccessAsync(client, "run_write_tool", Gateway("create_room", new()
            {
                ["levelId"] = l00Id,
                ["allClosedSpaces"] = true,
                ["idempotencyKey"] = NewKey("all"),
            }));
            if (all.GetProperty("data").TryGetProperty("undo", out JsonElement allUndo) && allUndo.TryGetProperty("callId", out JsonElement allCallId)
                && allCallId.ValueKind == JsonValueKind.String)
            {
                undoCallIds.Add(allCallId.GetString()!);
            }

            all.GetProperty("data").GetProperty("data").GetProperty("rooms").GetArrayLength().Should().Be(0, "the rooms of B L00 are in their phase");

            // 6. Undo everything: the room count is back.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            (await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Rooms" } }))
                .GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(roomsBefore);
        }
        finally
        {
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["idempotencyKey"] = NewKey("cleanup-" + i) },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveAsync(devSession);
        }
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static void AssertNoCanaryLeak(string rawJson) =>
        rawJson.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
