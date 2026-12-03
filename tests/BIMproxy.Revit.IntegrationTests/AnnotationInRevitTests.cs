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
/// Revit 2027 integration tests for <c>tag_elements</c>, <c>create_text_note</c>, <c>create_dimension</c> on
/// <c>BIMproxy-Test-Building.rvt</c>, through the optional tools gateway, then undone.
/// </summary>
public sealed class AnnotationInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Building_model_tags_doors_and_rooms_adds_a_text_and_a_dimension_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement views = await CallSuccessAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (floor plan B L01).");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync(devSession);
        long south = walls.Single(w => w.Mark == "B-L01-W1").Id;
        long east = walls.Single(w => w.Mark == "B-L01-W2").Id;
        long north = walls.Single(w => w.Mark == "B-L01-W3").Id;
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. Doors of B L01: dry run counts 2, then 2 tags, then a second call skips them.
            JsonElement dry = await CallSuccessAsync(client, "run_write_tool", Gateway("tag_elements", new()
            {
                ["viewId"] = planId,
                ["category"] = "OST_Doors",
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-doors"),
            }));
            dry.GetProperty("data").GetProperty("data").GetProperty("taggedCount").GetInt32().Should().Be(2);

            JsonElement doors = await CallSuccessAsync(client, "run_write_tool", Gateway("tag_elements", new()
            {
                ["viewId"] = planId,
                ["category"] = "Doors",
                ["idempotencyKey"] = NewKey("doors"),
            }));
            undoCallIds.Add(doors.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            doors.GetProperty("data").GetProperty("data").GetProperty("taggedCount").GetInt32().Should().Be(2);

            JsonElement again = await CallSuccessAsync(client, "run_write_tool", Gateway("tag_elements", new()
            {
                ["viewId"] = planId,
                ["category"] = "OST_Doors",
                ["idempotencyKey"] = NewKey("doors-again"),
            }));
            again.GetProperty("data").GetProperty("data").GetProperty("taggedCount").GetInt32().Should().Be(0);
            again.GetProperty("data").GetProperty("data").GetProperty("alreadyTaggedCount").GetInt32().Should().Be(2);

            // 2. Rooms of B L01 get room tags; room names stay out of the response.
            JsonElement rooms = await CallSuccessAsync(client, "run_write_tool", Gateway("tag_elements", new()
            {
                ["viewId"] = planId,
                ["category"] = "OST_Rooms",
                ["idempotencyKey"] = NewKey("rooms"),
            }));
            AssertNoCanaryLeak(rooms.GetRawText());
            undoCallIds.Add(rooms.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            rooms.GetProperty("data").GetProperty("data").GetProperty("taggedCount").GetInt32().Should().Be(3);

            // 3. A text note in the plan.
            JsonElement note = await CallSuccessAsync(client, "run_write_tool", Gateway("create_text_note", new()
            {
                ["viewId"] = planId,
                ["text"] = "Check fire rating",
                ["position"] = new Dictionary<string, object?> { ["x"] = 5.0, ["y"] = 5.0 },
                ["idempotencyKey"] = NewKey("note"),
            }));
            undoCallIds.Add(note.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);

            // 4. A dimension between the south and north walls (12 m apart on their axes).
            JsonElement dimension = await CallSuccessAsync(client, "run_write_tool", Gateway("create_dimension", new()
            {
                ["viewId"] = planId,
                ["ids"] = new[] { south, north },
                ["through"] = new Dictionary<string, object?> { ["x"] = 2.0, ["y"] = 6.0 },
                ["idempotencyKey"] = NewKey("dimension"),
            }));
            undoCallIds.Add(dimension.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            dimension.GetProperty("data").GetProperty("data").GetProperty("values")[0].GetDouble().Should().BeInRange(11.5, 12.5);

            CallToolResult notParallel = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_dimension", new()
            {
                ["viewId"] = planId,
                ["ids"] = new[] { south, east },
                ["through"] = new Dictionary<string, object?> { ["x"] = 2.0, ["y"] = 6.0 },
                ["idempotencyKey"] = NewKey("not-parallel"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            notParallel.IsError.Should().BeTrue();
            GetText(notParallel).Should().Contain("not parallel");

            // 5. Undo everything.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            JsonElement afterUndo = await CallSuccessAsync(client, "run_write_tool", Gateway("tag_elements", new()
            {
                ["viewId"] = planId,
                ["category"] = "OST_Doors",
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-after"),
            }));
            afterUndo.GetProperty("data").GetProperty("data").GetProperty("taggedCount").GetInt32().Should().Be(2, "the door tags were removed by undo");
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

    private static async Task<(long Id, string UniqueId, string Mark)[]> ListTestWallsAsync(ClientSession session)
    {
        JsonElement result = await session.Connection.SendRequestAsync(ListTestWallsMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        return result.GetProperty("walls")
            .EnumerateArray()
            .Select(w => (
                w.GetProperty("id").GetInt64(),
                w.GetProperty("uniqueId").GetString()!,
                w.GetProperty("mark").GetString()!))
            .ToArray();
    }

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
