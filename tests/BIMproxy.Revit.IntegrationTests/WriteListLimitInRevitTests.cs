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
/// ADR 0031 section 7 in Revit 2027: a write that creates more than 100 elements answers with 100 references and the
/// right total, and one <c>undo_action</c> removes all of them (the undo record reads the complete snapshot).
/// Runs on <c>BIMproxy-Test-Building.rvt</c>.
/// </summary>
public sealed class WriteListLimitInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const int WallCount = 110;

    [Fact]
    public async Task A_write_of_more_than_100_elements_lists_100_with_the_total_and_one_undo_removes_all()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levelsResp = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement? levelL01 = levelsResp.GetProperty("data").GetProperty("items").EnumerateArray()
            .FirstOrDefault(l => l.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(levelL01!.Value.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long levelId = levelL01.Value.GetProperty("element").GetProperty("id").GetInt64();

        (long Id, string UniqueId, string Mark)[] existing = await ListTestWallsAsync(devSession);
        JsonElement meta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { existing[0].Id } });
        long typeId = meta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
        int wallsBefore = existing.Length;
        await SaveWorkingCopyAsync(devSession);

        // A zigzag of 121 points makes 120 walls, 3 m apart from the building so that nothing is joined to existing walls.
        double[][] points = [.. Enumerable.Range(0, WallCount + 1).Select(i => new[] { 100.0 + (i * 2.0), 100.0 + ((i % 2) * 2.0) })];
        JsonElement response = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
        {
            ["points"] = points,
            ["typeId"] = typeId,
            ["baseLevelId"] = levelId,
            ["height"] = 3.0,
            ["idempotencyKey"] = NewKey("many-walls"),
        });

        JsonElement write = response.GetProperty("data");
        write.GetProperty("created").GetArrayLength().Should().Be(100);
        write.GetProperty("createdTotal").GetInt32().Should().BeGreaterThanOrEqualTo(WallCount);
        write.TryGetProperty("modifiedTotal", out _).Should().BeFalse("a list that was not cut has no total");
        write.GetProperty("data").GetProperty("walls").GetArrayLength().Should().Be(WallCount, "the tool data is not a cut list");
        (await ListTestWallsAsync(devSession)).Length.Should().Be(wallsBefore + WallCount);

        string callId = write.GetProperty("undo").GetProperty("callId").GetString()!;
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
        {
            ["callId"] = callId,
            ["confirm"] = true,
            ["idempotencyKey"] = NewKey("undo-many-walls"),
        });

        (await ListTestWallsAsync(devSession)).Length.Should().Be(wallsBefore, "one undo_action removes every created element, not only the 100 listed");
        await SaveWorkingCopyAsync(devSession);
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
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
