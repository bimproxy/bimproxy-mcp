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
/// Revit 2027 integration tests for <c>create_stairs</c> on <c>BIMproxy-Test-Building.rvt</c>, through the
/// optional tools gateway, then undone.
/// </summary>
public sealed class StairsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_creates_straight_and_l_shaped_stairs_refuses_a_short_path_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement l00 = levelItems.FirstOrDefault(l => l.GetProperty("name").GetString() == "B L00");
        Assert.SkipUnless(l00.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (levels B L00 and B L01).");
        long l00Id = l00.GetProperty("element").GetProperty("id").GetInt64();
        JsonElement l01 = levelItems.Single(l => l.GetProperty("name").GetString() == "B L01");
        long l01Id = l01.GetProperty("element").GetProperty("id").GetInt64();
        double height = l01.GetProperty("elevation").GetDouble() - l00.GetProperty("elevation").GetDouble();
        int stairsBefore = await CountAsync(client, "OST_Stairs");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. Dry run, then a straight stairs outside the building: risers times riser height is the storey height.
            Dictionary<string, object?> straightArguments = new()
            {
                ["baseLevelId"] = l00Id,
                ["topLevelId"] = l01Id,
                ["path"] = new[] { new[] { 40.0, 40.0 }, new[] { 52.0, 40.0 } },
                ["width"] = 1.2,
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-straight"),
            };
            JsonElement dry = await CallSuccessAsync(client, "run_write_tool", Gateway("create_stairs", straightArguments));
            dry.GetProperty("data").GetProperty("data").GetProperty("runs").GetArrayLength().Should().Be(1);
            (await CountAsync(client, "OST_Stairs")).Should().Be(stairsBefore, "a dry run leaves nothing");

            straightArguments["dryRun"] = false;
            straightArguments["idempotencyKey"] = NewKey("straight");
            JsonElement straight = await CallSuccessAsync(client, "run_write_tool", Gateway("create_stairs", straightArguments));
            AssertNoCanaryLeak(straight.GetRawText());
            undoCallIds.Add(straight.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement s = straight.GetProperty("data").GetProperty("data");
            s.GetProperty("runs").GetArrayLength().Should().Be(1);
            s.GetProperty("landings").GetArrayLength().Should().Be(0);
            s.GetProperty("width").GetDouble().Should().BeApproximately(1.2, 1e-6);
            (s.GetProperty("risers").GetInt32() * s.GetProperty("riserHeight").GetDouble()).Should().BeApproximately(height, 0.01);

            // 2. An L-shaped stairs: two runs and one landing.
            JsonElement l = await CallSuccessAsync(client, "run_write_tool", Gateway("create_stairs", new()
            {
                ["baseLevelId"] = l00Id,
                ["topLevelId"] = l01Id,
                ["path"] = new[] { new[] { 40.0, 50.0 }, new[] { 46.0, 50.0 }, new[] { 46.0, 58.0 } },
                ["idempotencyKey"] = NewKey("l-shaped"),
            }));
            undoCallIds.Add(l.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement ls = l.GetProperty("data").GetProperty("data");
            ls.GetProperty("runs").GetArrayLength().Should().Be(2);
            ls.GetProperty("landings").GetArrayLength().Should().Be(1);
            (await CountAsync(client, "OST_Stairs")).Should().Be(stairsBefore + 2);

            // 3. A path too short is refused with the length needed; a top level below the base too.
            CallToolResult shortPath = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_stairs", new()
            {
                ["baseLevelId"] = l00Id,
                ["topLevelId"] = l01Id,
                ["path"] = new[] { new[] { 40.0, 70.0 }, new[] { 41.5, 70.0 } },
                ["idempotencyKey"] = NewKey("short"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            shortPath.IsError.Should().BeTrue();
            GetText(shortPath).Should().Contain("do not fit").And.Contain("neededMetres");
            CallToolResult downwards = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_stairs", new()
            {
                ["baseLevelId"] = l01Id,
                ["topLevelId"] = l00Id,
                ["path"] = new[] { new[] { 40.0, 70.0 }, new[] { 52.0, 70.0 } },
                ["idempotencyKey"] = NewKey("down"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            downwards.IsError.Should().BeTrue();
            GetText(downwards).Should().Contain("above");

            // 4. Undo both: the stairs count is back.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            (await CountAsync(client, "OST_Stairs")).Should().Be(stairsBefore);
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

    private static async Task<int> CountAsync(McpClient client, string category) =>
        (await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { category } }))
            .GetProperty("data").GetProperty("totalCount").GetInt32();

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
