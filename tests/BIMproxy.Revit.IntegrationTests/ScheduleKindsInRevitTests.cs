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
/// Revit 2027 integration test for the <c>kind</c> of <c>create_schedule</c> on <c>BIMproxy-Test-Building.rvt</c>: a sheet list,
/// a key schedule and a material takeoff are created and read, the kinds that cannot apply are refused, then every call is undone.
/// Fields are built-in ids: the model is French.
/// </summary>
public sealed class ScheduleKindsInRevitTests
{
    [Fact]
    public async Task Building_model_creates_sheet_list_key_schedule_and_material_takeoff_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. Sheet list sorted by number: the generated sheet A-101 is a row.
            JsonElement sheets = await CreateAsync(client, undoCallIds, "sheets", new()
            {
                ["kind"] = "sheetList",
                ["name"] = "BIMproxy sheet list",
                ["fields"] = new[] { "SHEET_NUMBER", "SHEET_NAME" },
                ["sort"] = new[] { new Dictionary<string, object?> { ["field"] = "SHEET_NUMBER" } },
            });
            sheets.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Sheets");
            JsonElement sheetRows = await ReadAsync(client, sheets);
            sheetRows.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("cells")[0].GetString())
                .Should().Contain("A-101", sheetRows.GetRawText());

            // 2. Key schedule of rooms: the key name column comes first, the key parameter is returned.
            JsonElement keys = await CreateAsync(client, undoCallIds, "keys", new()
            {
                ["kind"] = "key",
                ["category"] = "OST_Rooms",
                ["name"] = "BIMproxy room keys",
                ["fields"] = new[] { "REF_TABLE_ELEM_NAME", "ROOM_FINISH_FLOOR" },
            });
            keys.GetProperty("columns")[0].GetProperty("parameter").GetString().Should().Be("REF_TABLE_ELEM_NAME");
            keys.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("parameter").GetString()).Should().Contain("ROOM_FINISH_FLOOR");
            keys.GetProperty("keyParameter").GetString().Should().NotBeNullOrEmpty();

            // 3. Material takeoff of walls: one row per wall and material.
            JsonElement takeoff = await CreateAsync(client, undoCallIds, "takeoff", new()
            {
                ["kind"] = "materialTakeoff",
                ["category"] = "Walls",
                ["name"] = "BIMproxy wall materials",
                ["fields"] = new[] { "MATERIAL_NAME", "MATERIAL_AREA" },
                ["filters"] = new[] { new Dictionary<string, object?> { ["field"] = "MATERIAL_AREA", ["operator"] = "greaterThan", ["value"] = 0 } },
            });
            takeoff.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Walls");
            JsonElement takeoffRows = await ReadAsync(client, takeoff);
            takeoffRows.GetProperty("totalCount").GetInt32().Should().BeGreaterThan(0, takeoffRows.GetRawText());

            // 4. Refusals: filters on a key schedule, a revision schedule in a project, an unknown note block family.
            JsonElement keyFilter = await RefusedAsync(client, "key-filter", new()
            {
                ["kind"] = "key",
                ["category"] = "OST_Rooms",
                ["name"] = "BIMproxy filtered keys",
                ["fields"] = new[] { "REF_TABLE_ELEM_NAME" },
                ["filters"] = new[] { new Dictionary<string, object?> { ["field"] = "REF_TABLE_ELEM_NAME", ["operator"] = "hasValue" } },
            });
            keyFilter.GetProperty("message").GetString().Should().Contain("cannot be filtered");

            JsonElement revision = await RefusedAsync(client, "revision", new()
            {
                ["kind"] = "revision",
                ["name"] = "BIMproxy revisions",
                ["fields"] = new[] { "PROJECT_REVISION_REVISION_NUM" },
            });
            revision.GetProperty("message").GetString().Should().Contain("title block family");

            JsonElement noteBlock = await RefusedAsync(client, "note-block", new()
            {
                ["kind"] = "noteBlock",
                ["family"] = "No such family",
                ["name"] = "BIMproxy notes",
                ["fields"] = new[] { "ALL_MODEL_MARK" },
            });
            noteBlock.GetProperty("details").TryGetProperty("available", out _).Should().BeTrue();

            // 5. Undo every schedule.
            List<long> ids = [sheets.GetProperty("schedule").GetProperty("id").GetInt64(), keys.GetProperty("schedule").GetProperty("id").GetInt64()];
            await UndoAsync(client, undoCallIds, "undo");
            foreach (long id in ids)
            {
                CallToolResult gone = await client.CallToolRoutedAsync("run_tool", Gateway("get_schedule_data", new() { ["scheduleId"] = id }), cancellationToken: TestContext.Current.CancellationToken);
                gone.IsError.Should().BeTrue("the schedule was removed by undo");
            }
        }
        finally
        {
            await UndoAsync(client, undoCallIds, "cleanup");
            await SaveAsync(devSession);
        }
    }

    private static async Task<JsonElement> CreateAsync(McpClient client, List<string> undoCallIds, string key, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = NewKey(key);
        JsonElement write = (await CallSuccessAsync(client, "run_write_tool", Gateway("create_schedule", arguments))).GetProperty("data");
        undoCallIds.Add(write.GetProperty("undo").GetProperty("callId").GetString()!);
        return write.GetProperty("data");
    }

    private static async Task<JsonElement> ReadAsync(McpClient client, JsonElement created)
    {
        JsonElement data = await CallSuccessAsync(client, "run_tool", Gateway("get_schedule_data", new() { ["scheduleId"] = created.GetProperty("schedule").GetProperty("id").GetInt64() }));
        AssertNoCanaryLeak(data.GetRawText());
        return data.GetProperty("data");
    }

    private static async Task<JsonElement> RefusedAsync(McpClient client, string key, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = NewKey(key);
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_schedule", arguments), cancellationToken: TestContext.Current.CancellationToken);
        string text = Text(result);
        result.IsError.Should().BeTrue(text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("error").Clone();
    }

    private static async Task UndoAsync(McpClient client, List<string> undoCallIds, string prefix)
    {
        for (int i = undoCallIds.Count - 1; i >= 0; i--)
        {
            CallToolResult undone = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["idempotencyKey"] = NewKey(prefix + "-" + i) },
                cancellationToken: TestContext.Current.CancellationToken);
            undone.IsError.Should().NotBe(true, Text(undone));
        }

        undoCallIds.Clear();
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
