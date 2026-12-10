// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: the ribbon command toggles the menu at the top-right anchor, a write from a real client never shows a
/// "done" pill, and a read from the integration-test client never shows a pill. The overlay is read through the
/// Debug-only <c>bimproxy/dev/overlay</c> method; the write is the Debug-only <c>dev_write_probe</c> on a working copy,
/// undone at the end.
/// </summary>
public sealed class OverlayInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string OverlayMethod = IpcProtocol.DevMethodPrefix + "overlay";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string PendingMethod = IpcProtocol.DevMethodPrefix + "pending";
    private const string UndoLastMethod = IpcProtocol.DevMethodPrefix + "undoLast";
    private const string TestClient = "BIMproxy.IntegrationTests";
    private const string RealClient = "claude-code";

    [Fact]
    public async Task The_ribbon_command_toggles_the_menu()
    {
        using ClientSession session = await ConnectAsync();

        JsonElement closedAtStart = await OverlayAsync(session, "closeMenu");
        closedAtStart.GetProperty("menuOpen").GetBoolean().Should().BeFalse();

        // "toggleMenu" runs the same action the loader's ribbon command finds in the application domain data.
        JsonElement opened = await OverlayAsync(session, "toggleMenu");
        opened.GetProperty("menuOpen").GetBoolean().Should().BeTrue();
        opened.GetProperty("pillVisible").GetBoolean().Should().BeFalse("the menu and the pill never share the anchor");

        JsonElement closed = await OverlayAsync(session, "toggleMenu");
        closed.GetProperty("menuOpen").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_write_from_a_real_client_never_shows_a_done_pill_and_a_test_client_read_never_shows_one()
    {
        using ClientSession session = await ConnectAsync();
        await ModelGuards.SkipUnlessModelHasWallsAsync(session); // dev undoLast does not run on the MEP model
        await OverlayAsync(session, "closeMenu");
        await SaveAsync(session);

        (long levelId, string name) = await LastLevelAsync(session);
        bool needsUndo = false;
        try
        {
            // The Pending pill stays until the user chooses: a set left by an earlier test of the suite must be kept
            // first, so that the check below is about the read and not about what ran before.
            await KeepPendingAsync(session);
            JsonElement clean = await WaitForPillAsync(session, visible: false, TimeSpan.FromSeconds(10));
            clean.GetProperty("pillVisible").GetBoolean().Should().BeFalse("no pill from an earlier test may be left");

            // 1. The integration-test client: a read never shows a pill (writes are always shown, whoever asks).
            ToolCallResult read = await CallAsync(session, "list_levels", TestClient, new Dictionary<string, object?>());
            read.IsError.Should().BeFalse(read.Content[0].Text);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            (await OverlayAsync(session, "state")).GetProperty("pillVisible").GetBoolean()
                .Should().BeFalse("reads of the integration-test client never show a pill");

            // 2. A real client: there is no "done" pill any more. The pill is Working while the call runs and then
            // Pending while the write is not kept (the set is the engine's, see PendingBadgeInRevitTests); it is never "Done".
            await WriteProbeAsync(session, RealClient, levelId, name + " R");
            needsUndo = true;
            DateTime watchUntil = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < watchUntil)
            {
                (await OverlayAsync(session, "state")).GetProperty("pillKind").GetString()
                    .Should().NotBe("Done", "a successful write alone shows no 'done' pill");
                await Task.Delay(150, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            if (needsUndo)
            {
                await UndoAsync(session);
            }

            await KeepPendingAsync(session);
            await SaveAsync(session);
        }
    }

    /// <summary>Keeps the pending set of the active document (the engine call of the badge's Keep button), so that no pill is left.</summary>
    private static async Task KeepPendingAsync(ClientSession session)
    {
        ToolCallResult documents = await CallAsync(session, "list_documents", TestClient, new Dictionary<string, object?>());
        documents.IsError.Should().BeFalse(documents.Content[0].Text);
        using JsonDocument document = JsonDocument.Parse(documents.Content[0].Text!);
        string documentId = document.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(d => d.GetProperty("isActive").GetBoolean())
            .GetProperty("documentId").GetString()!;
        _ = await session.Connection.SendRequestAsync(
            PendingMethod,
            ParseJson("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"),
            TestContext.Current.CancellationToken);
    }

    private static async Task<JsonElement> WaitForPillAsync(ClientSession session, bool visible, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        JsonElement state = await OverlayAsync(session, "state");
        while (state.GetProperty("pillVisible").GetBoolean() != visible && DateTime.UtcNow < deadline)
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
            state = await OverlayAsync(session, "state");
        }

        return state;
    }

    private static async Task WriteProbeAsync(ClientSession session, string client, long levelId, string newName)
    {
        ToolCallResult result = await CallAsync(session, "dev_write_probe", client, new Dictionary<string, object?>
        {
            ["createModelLine"] = true,
            ["levelId"] = levelId,
            ["newLevelName"] = newName,
        });
        result.IsError.Should().BeFalse(result.Content[0].Text);
    }

    private static async Task<(long Id, string Name)> LastLevelAsync(ClientSession session)
    {
        ToolCallResult levels = await CallAsync(session, "list_levels", TestClient, new Dictionary<string, object?>());
        levels.IsError.Should().BeFalse(levels.Content[0].Text);
        using JsonDocument document = JsonDocument.Parse(levels.Content[0].Text!);
        JsonElement last = document.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Last();
        return (last.GetProperty("element").GetProperty("id").GetInt64(), last.GetProperty("name").GetString()!);
    }

    private static async Task<ToolCallResult> CallAsync(ClientSession session, string tool, string client, Dictionary<string, object?> arguments)
    {
        JsonElement args = ParseJson(JsonSerializer.Serialize(arguments));
        JsonElement callParams = JsonSerializer.SerializeToElement(
            new ToolCallParams(tool, args, "overlay-" + Guid.NewGuid().ToString("N"), client),
            ContractsJsonContext.Default.ToolCallParams);
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.ToolsCallMethod, callParams, TestContext.Current.CancellationToken);
        return raw.Deserialize(ContractsJsonContext.Default.ToolCallResult)!;
    }

    private static Task<JsonElement> OverlayAsync(ClientSession session, string action) =>
        session.Connection.SendRequestAsync(OverlayMethod, ParseJson("{\"action\":\"" + action + "\"}"), TestContext.Current.CancellationToken);

    private static async Task UndoAsync(ClientSession session) =>
        _ = await session.Connection.SendRequestAsync(UndoLastMethod, ParseJson("{}"), TestContext.Current.CancellationToken);

    private static async Task SaveAsync(ClientSession session) =>
        _ = await session.Connection.SendRequestAsync(MutateLevelMethod, ParseJson("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

    private static async Task<ClientSession> ConnectAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(
            sessions[0],
            TestClient,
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
}
