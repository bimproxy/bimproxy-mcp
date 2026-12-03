// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// End-to-end Revit 2027 integration tests for DirectContext3D live view highlighting:
/// write highlight activation and 4 s expiry, eligible read highlights without modifying the document,
/// quiet behavior for list tools, replacement by the next action, History click re-highlight,
/// and the "Show the AI's actions in the view" off switch.
/// </summary>
public sealed class LiveViewInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string LiveViewMethod = IpcProtocol.DevMethodPrefix + "liveView";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Write_highlights_touched_elements_then_expires_after_four_seconds_without_changing_selection()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levelsResp = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levels = levelsResp.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        levels.Should().NotBeEmpty();
        long baseLevelId = levels[0].GetProperty("element").GetProperty("id").GetInt64();

        (long Id, string UniqueId, string Mark)[] existingWalls = await ListTestWallsAsync(devSession);
        Assert.SkipWhen(existingWalls.Length == 0, "Requires a model with walls (Levels, Offset or Building); the active model, e.g. the MEP model, has none.");
        JsonElement existingMeta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?>
        {
            ["ids"] = new[] { existingWalls[0].Id },
        });
        long wallTypeId = existingMeta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();

        var createdIdsToCleanup = new List<long>();
        await SetLiveViewEnabledAsync(devSession, true);
        await ClearLiveViewAsync(devSession);
        _ = await CallSuccessAsync(client, "set_selection", new Dictionary<string, object?> { ["ids"] = Array.Empty<long>() });
        await ClearLiveViewAsync(devSession);
        await SaveWorkingCopyAsync(devSession);

        try
        {
            // 1. Create 2 walls -> live-view server must become active with 2 elements and 2 boxes.
            JsonElement createResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[]
                {
                    new[] { 3.0, 22.0 },
                    new[] { 7.0, 22.0 },
                    new[] { 7.0, 25.0 },
                },
                ["closed"] = false,
                ["typeId"] = wallTypeId,
                ["baseLevelId"] = baseLevelId,
                ["height"] = 3.0,
                ["idempotencyKey"] = NewKey("create-walls"),
            });

            JsonElement writeData = createResp.GetProperty("data");
            string writeCallId = writeData.GetProperty("undo").GetProperty("callId").GetString()!;
            JsonElement[] walls = writeData.GetProperty("data").GetProperty("walls").EnumerateArray().ToArray();
            walls.Should().HaveCount(2);
            long[] createdIds = walls.Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            string[] createdUids = walls.Select(w => w.GetProperty("element").GetProperty("uniqueId").GetString()!).ToArray();
            createdIdsToCleanup.AddRange(createdIds);

            var timer = Stopwatch.StartNew();
            JsonElement activeStatus = await GetLiveViewStatusAsync(devSession);
            activeStatus.GetProperty("registered").GetBoolean().Should().BeTrue();
            activeStatus.GetProperty("enabled").GetBoolean().Should().BeTrue();
            activeStatus.GetProperty("active").GetBoolean().Should().BeTrue();
            activeStatus.GetProperty("elementCount").GetInt32().Should().Be(2);
            activeStatus.GetProperty("boxCount").GetInt32().Should().Be(2);
            string[] highlightedUids = activeStatus.GetProperty("uniqueIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
            highlightedUids.Should().Contain(createdUids);

            // Live view must never modify the user's selection.
            JsonElement selection = await CallSuccessAsync(client, "get_selection", new Dictionary<string, object?>());
            selection.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(0);

            // 2. Wait for automatic 4-second expiry (poll up to 7 seconds).
            JsonElement expiredStatus = activeStatus;
            while (timer.Elapsed < TimeSpan.FromSeconds(7))
            {
                expiredStatus = await GetLiveViewStatusAsync(devSession);
                if (!expiredStatus.GetProperty("active").GetBoolean())
                {
                    break;
                }

                await Task.Delay(200, TestContext.Current.CancellationToken);
            }

            timer.Stop();
            expiredStatus.GetProperty("active").GetBoolean().Should().BeFalse("highlight must expire automatically after 4 s");
            expiredStatus.GetProperty("elementCount").GetInt32().Should().Be(0);
            timer.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(3.5));

            // 3. History click on the create_wall entry re-highlights the same 2 walls without modifying the document.
            await SaveWorkingCopyAsync(devSession);
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();

            JsonElement rehighlighted = await HighlightHistoryAsync(devSession, writeCallId);
            rehighlighted.GetProperty("active").GetBoolean().Should().BeTrue();
            rehighlighted.GetProperty("elementCount").GetInt32().Should().Be(2);
            rehighlighted.GetProperty("uniqueIds").EnumerateArray().Select(e => e.GetString()!).Should().Contain(createdUids);
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse("history re-highlight must never modify the document");

            // 4. Clean up via undo_action.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = writeCallId,
                ["idempotencyKey"] = NewKey("undo-walls"),
            });
            createdIdsToCleanup.Clear();
        }
        finally
        {
            if (createdIdsToCleanup.Count > 0)
            {
                _ = await client.CallToolRoutedAsync(
                    "delete_elements",
                    new Dictionary<string, object?>
                    {
                        ["ids"] = createdIdsToCleanup.ToArray(),
                        ["confirm"] = true,
                        ["idempotencyKey"] = NewKey("cleanup-walls"),
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await ClearLiveViewAsync(devSession);
            await SetLiveViewEnabledAsync(devSession, true);
            await SaveWorkingCopyAsync(devSession);
        }
    }

    [Fact]
    public async Task Eligible_reads_highlight_without_modifying_document_list_stays_quiet_and_off_switch_disables_highlight()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync(devSession);
        Assert.SkipUnless(walls.Length >= 2, "Requires a model with at least 2 walls (Levels, Offset or Building); the active model has fewer.");
        long[] twoWallIds = [walls[0].Id, walls[1].Id];
        string[] twoWallUids = [walls[0].UniqueId, walls[1].UniqueId];

        await SetLiveViewEnabledAsync(devSession, true);
        await ClearLiveViewAsync(devSession);
        await SaveWorkingCopyAsync(devSession);
        (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();

        try
        {
            // 1. get_element highlights the 2 walls without modifying the document.
            _ = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?>
            {
                ["ids"] = twoWallIds,
            });

            JsonElement afterGetElement = await GetLiveViewStatusAsync(devSession);
            afterGetElement.GetProperty("active").GetBoolean().Should().BeTrue();
            afterGetElement.GetProperty("elementCount").GetInt32().Should().Be(2);
            afterGetElement.GetProperty("uniqueIds").EnumerateArray().Select(e => e.GetString()!).Should().Equal(twoWallUids);
            long genAfterGetElement = afterGetElement.GetProperty("generation").GetInt64();
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse("highlight must never modify the document");

            // 2. list_levels stays quiet (does not replace or clear the active highlight).
            _ = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
            JsonElement afterList = await GetLiveViewStatusAsync(devSession);
            afterList.GetProperty("generation").GetInt64().Should().Be(genAfterGetElement);

            // 3. get_element_geometry replaces the previous highlight with the 1 queried wall.
            _ = await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?>
            {
                ["ids"] = new[] { walls[0].Id },
                ["detail"] = "box",
            });

            JsonElement afterGeom = await GetLiveViewStatusAsync(devSession);
            afterGeom.GetProperty("active").GetBoolean().Should().BeTrue();
            afterGeom.GetProperty("elementCount").GetInt32().Should().Be(1);
            afterGeom.GetProperty("uniqueIds").EnumerateArray().Select(e => e.GetString()!).Should().Equal(walls[0].UniqueId);
            afterGeom.GetProperty("generation").GetInt64().Should().BeGreaterThan(genAfterGetElement);
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();

            // 4. Turning off the setting clears the highlight immediately and prevents further highlights.
            JsonElement afterOff = await SetLiveViewEnabledAsync(devSession, false);
            afterOff.GetProperty("enabled").GetBoolean().Should().BeFalse();
            afterOff.GetProperty("active").GetBoolean().Should().BeFalse();
            afterOff.GetProperty("elementCount").GetInt32().Should().Be(0);

            _ = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?>
            {
                ["ids"] = twoWallIds,
            });
            JsonElement whileOff = await GetLiveViewStatusAsync(devSession);
            whileOff.GetProperty("active").GetBoolean().Should().BeFalse("nothing must be highlighted while the setting is off");
            whileOff.GetProperty("elementCount").GetInt32().Should().Be(0);
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();
        }
        finally
        {
            await SetLiveViewEnabledAsync(devSession, true);
            await ClearLiveViewAsync(devSession);
        }
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static Task<JsonElement> GetLiveViewStatusAsync(ClientSession session) =>
        session.Connection.SendRequestAsync(LiveViewMethod, ParseJson("{\"action\":\"status\"}"), TestContext.Current.CancellationToken);

    private static Task<JsonElement> ClearLiveViewAsync(ClientSession session) =>
        session.Connection.SendRequestAsync(LiveViewMethod, ParseJson("{\"action\":\"clear\"}"), TestContext.Current.CancellationToken);

    private static Task<JsonElement> SetLiveViewEnabledAsync(ClientSession session, bool enabled) =>
        session.Connection.SendRequestAsync(
            LiveViewMethod,
            ParseJson("{\"action\":\"setEnabled\",\"enabled\":" + (enabled ? "true" : "false") + "}"),
            TestContext.Current.CancellationToken);

    private static Task<JsonElement> HighlightHistoryAsync(ClientSession session, string callId) =>
        session.Connection.SendRequestAsync(
            LiveViewMethod,
            ParseJson("{\"action\":\"highlightHistory\",\"callId\":" + JsonSerializer.Serialize(callId) + "}"),
            TestContext.Current.CancellationToken);

    private static async Task<bool> GetActiveDocumentIsModifiedAsync(ClientSession session)
    {
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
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

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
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
