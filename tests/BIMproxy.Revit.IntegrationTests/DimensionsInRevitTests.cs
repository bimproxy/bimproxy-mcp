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
/// Revit 2027 integration tests for dimensions and annotation gaps on <c>BIMproxy-Test-Building.rvt</c> (plan B L01),
/// through the optional tools gateway: the doors show up as undimensioned, a door is dimensioned on its edges and then on its
/// centre together with a grid, the gap disappears, bad requests are refused with a hint, then everything is undone.
/// </summary>
public sealed class DimensionsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_doors_are_dimensioned_by_edges_gaps_shrink_and_refusals_are_clean()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement views = await CallAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan B L01).");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(dev);
        var pending = new List<string>();

        try
        {
            // 1. The doors of the plan are reported as undimensioned.
            List<long> doorsBefore = await UndimensionedDoorsAsync(client, planId);
            Assert.SkipWhen(doorsBefore.Count == 0, "Requires doors in plan B L01.");
            long door = doorsBefore[0];

            // 2. One door, edges: the dimension measures the door width and the gap disappears.
            JsonElement edges = await WriteAsync(client, "create_dimension", new()
            {
                ["viewId"] = planId,
                ["ids"] = new[] { door },
                ["anchor"] = "edges",
                ["through"] = new Dictionary<string, object?> { ["x"] = 5.0, ["y"] = 5.0 },
            });
            pending.Add(UndoId(edges));
            double width = edges.GetProperty("data").GetProperty("data").GetProperty("values")[0].GetDouble();
            width.Should().BeInRange(0.5, 3.0, "a door is between 0.5 m and 3 m wide");
            (await UndimensionedDoorsAsync(client, planId)).Should().NotContain(door).And.HaveCount(doorsBefore.Count - 1);

            // 3. The same door by its centre needs a second element: a refusal with a hint when there is only one.
            CallToolResult single = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_dimension", new()
            {
                ["viewId"] = planId,
                ["ids"] = new[] { door },
                ["through"] = new Dictionary<string, object?> { ["x"] = 5.0, ["y"] = 5.0 },
                ["idempotencyKey"] = Key("single"),
            }), cancellationToken: Ct);
            single.IsError.Should().BeTrue();
            Text(single).Should().Contain("hint");

            // 4. A straight wall has no arc: radial refused with a hint, nothing created.
            JsonElement walls = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1 });
            long wall = walls.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
            CallToolResult radial = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_dimension", new()
            {
                ["viewId"] = planId,
                ["ids"] = new[] { wall },
                ["kind"] = "radial",
                ["idempotencyKey"] = Key("radial"),
            }), cancellationToken: Ct);
            radial.IsError.Should().BeTrue();
            Text(radial).Should().Contain("hint");

            // 5. A section or elevation dimension needs an elevation.
            JsonElement elevations = await CallAsync(client, "list_views", new() { ["viewType"] = "Elevation" });
            JsonElement elevation = elevations.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault();
            if (elevation.ValueKind == JsonValueKind.Object)
            {
                long elevationId = elevation.GetProperty("element").GetProperty("id").GetInt64();
                CallToolResult missing = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_dimension", new()
                {
                    ["viewId"] = elevationId,
                    ["ids"] = new[] { door, door },
                    ["idempotencyKey"] = Key("elevation"),
                }), cancellationToken: Ct);
                missing.IsError.Should().BeTrue();
                Text(missing).Should().Contain("elevation");
            }

            // 6. Undo: the door is undimensioned again.
            pending.Reverse();
            foreach (string callId in pending)
            {
                _ = await CallAsync(client, "undo_action", new() { ["callId"] = callId, ["idempotencyKey"] = Key("undo") });
            }

            pending.Clear();
            (await UndimensionedDoorsAsync(client, planId)).Should().HaveCount(doorsBefore.Count);
        }
        finally
        {
            pending.Reverse();
            foreach (string callId in pending)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<List<long>> UndimensionedDoorsAsync(McpClient client, long viewId)
    {
        JsonElement gaps = await CallAsync(client, "run_tool", new()
        {
            ["tool"] = "find_annotation_gaps",
            ["arguments"] = new Dictionary<string, object?> { ["viewId"] = viewId, ["check"] = "undimensioned", ["limit"] = 500 },
        });
        return gaps.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("category").GetString() == "OST_Doors")
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .ToList();
    }

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key(tool);
        return await CallAsync(client, "run_write_tool", Gateway(tool, arguments));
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
