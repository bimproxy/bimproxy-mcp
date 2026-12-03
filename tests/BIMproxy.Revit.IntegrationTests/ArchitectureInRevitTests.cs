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
/// Revit 2027 integration tests for the (<c>create_floor</c>, <c>create_ceiling</c>, <c>create_roof</c>,
/// <c>create_reference_plane</c>) on <c>BIMproxy-Test-Building.rvt</c>, through the optional tools gateway, then undone.
/// </summary>
public sealed class ArchitectureInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Building_model_creates_a_floor_a_ceiling_a_roof_and_a_reference_plane_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement l01 = levelItems.FirstOrDefault(l => l.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(l01.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long l01Id = l01.GetProperty("element").GetProperty("id").GetInt64();
        long roofLevelId = levelItems.Single(l => l.GetProperty("name").GetString() == "B Roof").GetProperty("element").GetProperty("id").GetInt64();
        long l00Id = levelItems.Single(l => l.GetProperty("name").GetString() == "B L00").GetProperty("element").GetProperty("id").GetInt64();
        long[] l01Walls = (await ListTestWallsAsync(devSession)).Where(w => w.Mark is "B-L01-W1" or "B-L01-W2" or "B-L01-W3" or "B-L01-W4").OrderBy(w => w.Mark, StringComparer.Ordinal).Select(w => w.Id).ToArray();
        l01Walls.Should().HaveCount(4);
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. Floor on B Roof (B L00 and B L01 already have floors: an overlap is refused by Revit), outlined by the 4
            //    exterior walls of B L01 in any order: dry run first, then for real.
            long[] shuffled = [l01Walls[2], l01Walls[0], l01Walls[3], l01Walls[1]];
            JsonElement dry = await CallSuccessAsync(client, "run_write_tool", Gateway("create_floor", new()
            {
                ["wallIds"] = shuffled,
                ["levelId"] = roofLevelId,
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-floor"),
            }));
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();

            JsonElement floor = await CallSuccessAsync(client, "run_write_tool", Gateway("create_floor", new()
            {
                ["wallIds"] = shuffled,
                ["levelId"] = roofLevelId,
                ["idempotencyKey"] = NewKey("floor"),
            }));
            AssertNoCanaryLeak(floor.GetRawText());
            undoCallIds.Add(floor.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement floorData = floor.GetProperty("data").GetProperty("data");
            floorData.GetProperty("edgeCount").GetInt32().Should().Be(4);
            floorData.GetProperty("area").GetDouble().Should().BeGreaterThan(20);
            floorData.GetProperty("level").GetProperty("id").GetInt64().Should().Be(roofLevelId);

            // 2. Ceiling from points, 2.6 m above B L01: 4 x 3 = 12 m2.
            JsonElement ceiling = await CallSuccessAsync(client, "run_write_tool", Gateway("create_ceiling", new()
            {
                ["outline"] = new[] { new[] { 1.0, 1.0 }, new[] { 5.0, 1.0 }, new[] { 5.0, 4.0 }, new[] { 1.0, 4.0 } },
                ["levelId"] = l01Id,
                ["offset"] = 2.6,
                ["idempotencyKey"] = NewKey("ceiling"),
            }));
            undoCallIds.Add(ceiling.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement ceilingData = ceiling.GetProperty("data").GetProperty("data");
            ceilingData.GetProperty("area").GetDouble().Should().BeApproximately(12, 0.05);
            ceilingData.GetProperty("offset").GetDouble().Should().BeApproximately(2.6, 0.001);

            // 3. A crossing outline is refused before Revit, with the index of the bad edge.
            CallToolResult bowtie = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_ceiling", new()
            {
                ["outline"] = new[] { new[] { 0.0, 0.0 }, new[] { 4.0, 4.0 }, new[] { 4.0, 0.0 }, new[] { 0.0, 4.0 } },
                ["levelId"] = l01Id,
                ["offset"] = 2.6,
                ["idempotencyKey"] = NewKey("bowtie"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            bowtie.IsError.Should().BeTrue();
            GetText(bowtie).Should().Contain("crosses itself");

            // 4. Hip roof 0.5 m above B Roof (over the new floor) on the footprint of the B L01 walls, 30 degrees.
            JsonElement roof = await CallSuccessAsync(client, "run_write_tool", Gateway("create_roof", new()
            {
                ["wallIds"] = l01Walls,
                ["levelId"] = roofLevelId,
                ["slopeDegrees"] = 30,
                ["offset"] = 0.5,
                ["idempotencyKey"] = NewKey("roof"),
            }));
            undoCallIds.Add(roof.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement roofData = roof.GetProperty("data").GetProperty("data");
            roofData.GetProperty("slopeDegrees").GetDouble().Should().Be(30);
            roofData.GetProperty("edgeCount").GetInt32().Should().Be(4);

            // 5. Reference plane on B L00 with a name; the same name again is refused.
            JsonElement plane = await CallSuccessAsync(client, "run_write_tool", Gateway("create_reference_plane", new()
            {
                ["start"] = new Dictionary<string, object?> { ["x"] = 0.0, ["y"] = -2.0 },
                ["end"] = new Dictionary<string, object?> { ["x"] = 0.0, ["y"] = 10.0 },
                ["levelId"] = l00Id,
                ["name"] = "BIMproxy axis A",
                ["idempotencyKey"] = NewKey("plane"),
            }));
            undoCallIds.Add(plane.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            plane.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(12, 0.001);

            CallToolResult duplicate = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_reference_plane", new()
            {
                ["start"] = new Dictionary<string, object?> { ["x"] = 3.0, ["y"] = 0.0 },
                ["end"] = new Dictionary<string, object?> { ["x"] = 3.0, ["y"] = 5.0 },
                ["levelId"] = l00Id,
                ["name"] = "bimproxy AXIS a",
                ["idempotencyKey"] = NewKey("plane-dup"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            duplicate.IsError.Should().BeTrue();
            GetText(duplicate).Should().Contain("already has this name");

            // 6. Undo everything, newest first: the model is back as before.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            JsonElement floorsAfter = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Ceilings" } });
            floorsAfter.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(0, "the ceiling was removed by undo");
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
