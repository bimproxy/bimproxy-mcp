// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for <c>modify_elements</c>, toolset <c>elements</c> on
/// <c>BIMproxy-Test-Building.rvt</c>: move, copy as an array, rotate, mirror, pin, change type, align and joins, each one undone, and
/// the model back to its start.
/// </summary>
public sealed class ElementOperationsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Move_copy_rotate_mirror_pin_and_change_type_are_each_undone_exactly()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallAsync(client, "list_levels", new());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);

        // A free-standing wall away from the building: joins and hosted doors of the test walls stay out of the way.
        long l01 = levels.GetProperty("data").GetProperty("items").EnumerateArray().First(l => l.GetProperty("name").GetString() == "B L01").GetProperty("element").GetProperty("id").GetInt64();
        int wallsBefore = await CountAsync(client, "OST_Walls");
        JsonElement createdWall = await CallAsync(client, "create_wall", new()
        {
            ["points"] = new[] { new[] { 40.0, 0.0 }, new[] { 46.0, 0.0 } },
            ["baseLevelId"] = l01,
            ["height"] = 3.0,
            ["typeId"] = 1740,
            ["idempotencyKey"] = Key("wall"),
        });
        var pending = new List<string> { UndoId(createdWall) };
        long wall = createdWall.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
        Box start = await BoxAsync(client, wall);
        wallsBefore++;
        await SaveAsync(dev);

        try
        {
            // 1. Optional tool, reached through the write gateway.
            JsonElement described = await CallAsync(client, "describe_tool", new() { ["tool"] = "modify_elements" });
            described.GetProperty("data").GetProperty("callWith").GetString().Should().Be("run_write_tool");

            // 2. Dry run changes nothing; the move goes 1.5 m along X, then one undo puts it back.
            _ = await WriteAsync(client, Args(wall, "move", ("vector", new[] { 1.5, 0 }), ("dryRun", true)));
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");
            JsonElement moved = await WriteAsync(client, Args(wall, "move", ("vector", new[] { 1.5, 0 })));
            moved.GetProperty("data").GetProperty("data").GetProperty("modified").GetArrayLength().Should().Be(1);
            (await BoxAsync(client, wall)).MinX.Should().BeApproximately(start.MinX + 1.5, 0.001);
            await UndoAsync(client, moved);
            (await BoxAsync(client, wall)).Should().Be(start);

            // 3. A linear array of 3 copies, 4 m apart; undo deletes them all.
            JsonElement copied = await WriteAsync(client, Args(wall, "copy", ("vector", new[] { 0, -4.0 }), ("count", 3)));
            pending.Add(UndoId(copied));
            copied.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().BeGreaterThanOrEqualTo(3);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 3);
            await UndoAsync(client, copied);
            pending.RemoveAt(pending.Count - 1);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore);

            // 4. Rotation by 90 degrees about the start of the box, then undo.
            JsonElement rotated = await WriteAsync(client, Args(wall, "rotate", ("center", new[] { start.MinX, start.MinY }), ("angle", 90.0)));
            Box turned = await BoxAsync(client, wall);
            (turned.MaxX - turned.MinX).Should().BeApproximately(start.MaxY - start.MinY, 0.01, "X and Y sizes swap");
            await UndoAsync(client, rotated);
            (await BoxAsync(client, wall)).Should().Be(start);

            // 5. Mirror about a vertical line x = minX - 2 (in place), then undo.
            double axisX = start.MinX - 2;
            JsonElement mirrored = await WriteAsync(client, Args(wall, "mirror", ("axis", new[] { new[] { axisX, 0.0 }, new[] { axisX, 10.0 } })));
            (await BoxAsync(client, wall)).MaxX.Should().BeApproximately((2 * axisX) - start.MinX, 0.01);
            await UndoAsync(client, mirrored);
            (await BoxAsync(client, wall)).Should().Be(start);

            // 6. Pinned: a move is refused with the way out; undo of the pin unpins it.
            JsonElement pinned = await WriteAsync(client, Args(wall, "pin"));
            pending.Add(UndoId(pinned));
            CallToolResult refused = await client.CallToolRoutedAsync("run_write_tool", Gateway(Args(wall, "move", ("vector", new[] { 1.0, 0 }), ("idempotencyKey", Key("refused")))), cancellationToken: Ct);
            refused.IsError.Should().BeTrue();
            Text(refused).Should().Contain("unpin");
            await UndoAsync(client, pinned);
            pending.RemoveAt(pending.Count - 1);

            // 7. Change of type to another wall type, then undo.
            long typeBefore = await TypeIdAsync(client, wall);
            JsonElement types = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 50 });
            long otherType = types.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(t => t.GetProperty("element").GetProperty("id").GetInt64())
                .First(id => id != typeBefore);
            JsonElement retyped = await WriteAsync(client, Args(wall, "change_type", ("typeId", otherType)));
            (await TypeIdAsync(client, wall)).Should().Be(otherType);
            await UndoAsync(client, retyped);
            (await TypeIdAsync(client, wall)).Should().Be(typeBefore);

            // 8. Wrong arguments are refused before Revit sees them.
            CallToolResult noVector = await client.CallToolRoutedAsync("run_write_tool", Gateway(Args(wall, "move", ("idempotencyKey", Key("no-vector")))), cancellationToken: Ct);
            Text(noVector).Should().Contain("vector");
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

    [Fact]
    public async Task Align_join_switch_join_order_and_unjoin_are_each_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallAsync(client, "list_levels", new());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);

        long l01 = levels.GetProperty("data").GetProperty("items").EnumerateArray().First(l => l.GetProperty("name").GetString() == "B L01").GetProperty("element").GetProperty("id").GetInt64();
        var pending = new List<string>();

        try
        {
            // Wall A, wall B parallel to it, wall C overlapping A along its length.
            long wallA = await CreateWallAsync(client, l01, [40.0, 0.0], [46.0, 0.0], pending);
            long wallB = await CreateWallAsync(client, l01, [50.0, 3.0], [56.0, 3.0], pending);
            long wallC = await CreateWallAsync(client, l01, [41.0, 0.1], [45.0, 0.1], pending);
            await SaveAsync(dev);

            // 1. Align the centre of B on the centre line of A (Y), then undo.
            Box boxA = await BoxAsync(client, wallA);
            Box startB = await BoxAsync(client, wallB);
            double centreY = (boxA.MinY + boxA.MaxY) / 2;
            JsonElement aligned = await WriteAsync(client, new Dictionary<string, object?>
            {
                ["ids"] = new[] { wallB },
                ["operation"] = "align",
                ["alignAxis"] = "y",
                ["alignValue"] = centreY,
                ["alignAnchor"] = "center",
            });
            Box movedB = await BoxAsync(client, wallB);
            ((movedB.MinY + movedB.MaxY) / 2).Should().BeApproximately(centreY, 0.002);
            await UndoAsync(client, aligned);
            (await BoxAsync(client, wallB)).Should().Be(startB);

            // 2. Join A and C, switch the join order, unjoin; the last two are undone right away.
            JsonElement joined = await WriteAsync(client, JoinArgs("join", wallA, wallC));
            pending.Add(UndoId(joined));
            JsonElement switched = await WriteAsync(client, JoinArgs("switch_join_order", wallA, wallC));
            await UndoAsync(client, switched);
            JsonElement unjoined = await WriteAsync(client, JoinArgs("unjoin", wallA, wallC));
            await UndoAsync(client, unjoined);
            await UndoAsync(client, joined);
            pending.RemoveAt(pending.Count - 1);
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

    private static Dictionary<string, object?> JoinArgs(string operation, long first, long other) =>
        new() { ["ids"] = new[] { first, other }, ["operation"] = operation };

    private static async Task<long> CreateWallAsync(McpClient client, long level, double[] from, double[] to, List<string> pending)
    {
        JsonElement created = await CallAsync(client, "create_wall", new()
        {
            ["points"] = new[] { from, to },
            ["baseLevelId"] = level,
            ["height"] = 3.0,
            ["typeId"] = 1740,
            ["idempotencyKey"] = Key("wall"),
        });
        pending.Add(UndoId(created));
        return created.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Args(long id, string operation, params (string Name, object? Value)[] extra)
    {
        var arguments = new Dictionary<string, object?> { ["ids"] = new[] { id }, ["operation"] = operation };
        foreach ((string name, object? value) in extra)
        {
            arguments[name] = value;
        }

        return arguments;
    }

    private static Dictionary<string, object?> Gateway(Dictionary<string, object?> arguments) =>
        new() { ["tool"] = "modify_elements", ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<JsonElement> WriteAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key((string)arguments["operation"]!);
        }

        return await CallAsync(client, "run_write_tool", Gateway(arguments));
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<Box> BoxAsync(McpClient client, long id)
    {
        JsonElement result = await CallAsync(client, "get_element_geometry", new() { ["ids"] = new[] { id } });
        JsonElement box = result.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box");
        return new Box(
            Math.Round(box.GetProperty("min").GetProperty("x").GetDouble(), 3),
            Math.Round(box.GetProperty("min").GetProperty("y").GetDouble(), 3),
            Math.Round(box.GetProperty("max").GetProperty("x").GetDouble(), 3),
            Math.Round(box.GetProperty("max").GetProperty("y").GetDouble(), 3));
    }

    private static async Task<long> TypeIdAsync(McpClient client, long id)
    {
        JsonElement result = await CallAsync(client, "get_element", new() { ["ids"] = new[] { id } });
        return result.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { category }, ["fields"] = Array.Empty<string>(), ["limit"] = 500 });
        return result.GetProperty("data").GetProperty("items").GetArrayLength();
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<bool> IsModifiedAsync(ClientSession dev)
    {
        JsonElement raw = await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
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

    private sealed record Box(double MinX, double MinY, double MaxX, double MaxY);
}
