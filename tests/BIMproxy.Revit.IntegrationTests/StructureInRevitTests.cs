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
/// Revit 2027 integration tests for <c>create_column</c>, <c>create_beam</c>, <c>place_instance</c> on
/// <c>BIMproxy-Test-Building.rvt</c>, through the optional tools gateway, then undone.
/// </summary>
public sealed class StructureInRevitTests
{
    [Fact]
    public async Task Building_model_places_columns_on_grids_a_beam_and_a_free_instance_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement l00 = levelItems.FirstOrDefault(l => l.GetProperty("name").GetString() == "B L00");
        Assert.SkipUnless(l00.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long l00Id = l00.GetProperty("element").GetProperty("id").GetInt64();
        long l01Id = levelItems.Single(l => l.GetProperty("name").GetString() == "B L01").GetProperty("element").GetProperty("id").GetInt64();
        long archColumnType = (await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Columns" }))
            .GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        long doorType = (await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Doors" }))
            .GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. Two vertical and two horizontal grids crossing over the building (6 m x 6 m bay).
            var grids = new List<long>();
            foreach ((string name, double[] start, double[] end) in new[]
            {
                ("BIM-A", new[] { 4.0, -2.0 }, new[] { 4.0, 14.0 }),
                ("BIM-B", new[] { 10.0, -2.0 }, new[] { 10.0, 14.0 }),
                ("BIM-1", new[] { -2.0, 3.0 }, new[] { 22.0, 3.0 }),
                ("BIM-2", new[] { -2.0, 9.0 }, new[] { 22.0, 9.0 }),
            })
            {
                JsonElement grid = await CallSuccessAsync(client, "create_grid", new Dictionary<string, object?>
                {
                    ["name"] = name,
                    ["start"] = start,
                    ["end"] = end,
                    ["idempotencyKey"] = NewKey("grid-" + name),
                });
                undoCallIds.Add(grid.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
                grids.Add(grid.GetProperty("data").GetProperty("data").GetProperty("grid").GetProperty("element").GetProperty("id").GetInt64());
            }

            // 2. Columns at the 4 intersections, B L00 to B L01: dry run first.
            JsonElement dry = await CallSuccessAsync(client, "run_write_tool", Gateway("create_column", new()
            {
                ["gridIds"] = grids,
                ["baseLevelId"] = l00Id,
                ["topLevelId"] = l01Id,
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-columns"),
            }));
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();

            JsonElement columns = await CallSuccessAsync(client, "run_write_tool", Gateway("create_column", new()
            {
                ["gridIds"] = grids,
                ["baseLevelId"] = l00Id,
                ["topLevelId"] = l01Id,
                ["idempotencyKey"] = NewKey("columns"),
            }));
            AssertNoCanaryLeak(columns.GetRawText());
            undoCallIds.Add(columns.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement[] created = columns.GetProperty("data").GetProperty("data").GetProperty("columns").EnumerateArray().ToArray();
            created.Should().HaveCount(4);
            created.Select(c => (Math.Round(c.GetProperty("x").GetDouble(), 3), Math.Round(c.GetProperty("y").GetDouble(), 3)))
                .Should().BeEquivalentTo([(4.0, 3.0), (4.0, 9.0), (10.0, 3.0), (10.0, 9.0)]);

            // 3. A beam on B L01 along BIM-1 between BIM-A and BIM-B: 6 m.
            JsonElement beam = await CallSuccessAsync(client, "run_write_tool", Gateway("create_beam", new()
            {
                ["alongGridId"] = grids[2],
                ["betweenGridIds"] = new[] { grids[0], grids[1] },
                ["levelId"] = l01Id,
                ["idempotencyKey"] = NewKey("beam"),
            }));
            undoCallIds.Add(beam.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            beam.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(6, 0.001);

            // 4. An architectural column at a point, rotated; a door type and a host on a level-based family are refused.
            JsonElement instance = await CallSuccessAsync(client, "run_write_tool", Gateway("place_instance", new()
            {
                ["typeId"] = archColumnType,
                ["point"] = new[] { 16.0, 6.0 },
                ["levelId"] = l00Id,
                ["rotationDegrees"] = 45,
                ["idempotencyKey"] = NewKey("instance"),
            }));
            undoCallIds.Add(instance.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            instance.GetProperty("data").GetProperty("data").TryGetProperty("host", out _).Should().BeFalse("a level-based instance has no host");

            CallToolResult door = await client.CallToolRoutedAsync("run_write_tool", Gateway("place_instance", new()
            {
                ["typeId"] = doorType,
                ["point"] = new[] { 16.0, 6.0 },
                ["levelId"] = l00Id,
                ["idempotencyKey"] = NewKey("door"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            door.IsError.Should().BeTrue();
            Text(door).Should().Contain("place_hosted_instance");

            CallToolResult hosted = await client.CallToolRoutedAsync("run_write_tool", Gateway("place_instance", new()
            {
                ["typeId"] = archColumnType,
                ["point"] = new[] { 16.0, 6.0 },
                ["levelId"] = l00Id,
                ["hostId"] = grids[0],
                ["idempotencyKey"] = NewKey("hosted"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            hosted.IsError.Should().BeTrue();
            Text(hosted).Should().Contain("face-based");

            // 5. Undo everything: no structural column left.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            (await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_StructuralColumns", "OST_StructuralFraming", "OST_Columns" } }))
                .GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(0);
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
