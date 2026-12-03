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
/// Revit 2027 integration tests for <c>create_schedule</c>, <c>get_schedule_data</c> on
/// <c>BIMproxy-Test-Building.rvt</c>, through the optional tools gateway, with a leak check on room data.
/// </summary>
public sealed class SchedulesInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_creates_door_and_room_schedules_reads_them_without_leaks_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. Unknown field: refused with the available fields.
            CallToolResult unknown = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_schedule", new()
            {
                ["category"] = "OST_Doors",
                ["name"] = "BIMproxy doors",
                ["fields"] = new[] { "No such field" },
                ["idempotencyKey"] = NewKey("unknown-field"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            unknown.IsError.Should().BeTrue();
            GetText(unknown).Should().Contain("available");

            // 2. Door schedule sorted by mark: 4 doors in the model.
            JsonElement doors = await CallSuccessAsync(client, "run_write_tool", Gateway("create_schedule", new()
            {
                ["category"] = "Doors",
                ["name"] = "BIMproxy doors",
                ["fields"] = new[] { "ALL_MODEL_MARK", "ELEM_TYPE_PARAM" },
                ["sort"] = new[] { new Dictionary<string, object?> { ["field"] = "ALL_MODEL_MARK" } },
                ["idempotencyKey"] = NewKey("doors"),
            }));
            JsonElement doorsWrite = doors.GetProperty("data");
            undoCallIds.Add(doorsWrite.GetProperty("undo").GetProperty("callId").GetString()!);
            long doorScheduleId = doorsWrite.GetProperty("data").GetProperty("schedule").GetProperty("id").GetInt64();
            doorsWrite.GetProperty("data").GetProperty("columns").GetArrayLength().Should().Be(2);
            doorsWrite.GetProperty("data").GetProperty("columns")[0].GetProperty("parameter").GetString().Should().Be("ALL_MODEL_MARK");

            JsonElement phase = await CallSuccessAsync(client, "get_parameters", new Dictionary<string, object?> { ["id"] = doorScheduleId, ["parameters"] = new[] { "VIEW_PHASE" } });
            phase.GetProperty("data").GetProperty("items")[0].GetProperty("displayValue").GetString().Should().Be("Phase 3", "new schedules show the last phase");
            JsonElement doorData = await CallSuccessAsync(client, "run_tool", Gateway("get_schedule_data", new() { ["scheduleId"] = doorScheduleId }));
            doorData.GetProperty("data").GetProperty("columns").GetArrayLength().Should().Be(2);
            doorData.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(4, doorData.GetRawText());

            // 3. Room schedule with names and comments: canary values never reach the AI.
            JsonElement rooms = await CallSuccessAsync(client, "run_write_tool", Gateway("create_schedule", new()
            {
                ["category"] = "OST_Rooms",
                ["name"] = "BIMproxy rooms",
                ["fields"] = new[] { "ROOM_NUMBER", "ROOM_NAME", "ALL_MODEL_INSTANCE_COMMENTS" },
                ["filters"] = new[] { new Dictionary<string, object?> { ["field"] = "ROOM_NUMBER", ["operator"] = "beginsWith", ["value"] = "1" } },
                ["idempotencyKey"] = NewKey("rooms"),
            }));
            JsonElement roomsWrite = rooms.GetProperty("data");
            undoCallIds.Add(roomsWrite.GetProperty("undo").GetProperty("callId").GetString()!);
            long roomScheduleId = roomsWrite.GetProperty("data").GetProperty("schedule").GetProperty("id").GetInt64();

            JsonElement roomData = await CallSuccessAsync(client, "run_tool", Gateway("get_schedule_data", new() { ["scheduleId"] = roomScheduleId }));
            AssertNoCanaryLeak(roomData.GetRawText());
            roomData.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(3, "the filter keeps rooms 101 to 103: " + roomData.GetRawText());
            roomData.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(r => r.GetProperty("cells")[0].GetString())
                .Should().Equal("101", "102", "103");

            // 4. Undo both schedules.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            CallToolResult gone = await client.CallToolRoutedAsync("run_tool", Gateway("get_schedule_data", new() { ["scheduleId"] = doorScheduleId }), cancellationToken: TestContext.Current.CancellationToken);
            gone.IsError.Should().BeTrue("the schedule was removed by undo");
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

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

    private static void AssertNoCanaryLeak(string rawJson) =>
        rawJson.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = GetText(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, ParseJson("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
    }

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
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
