// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for <c>undo_action</c> and conflict detection.
/// </summary>
public sealed class UndoActionInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string DevWriteProbeTool = "dev_write_probe";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Create_and_modify_can_be_undone_and_user_change_or_deletion_returns_undo_conflict()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1",
            "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");

        using ClientSession devSession = await ConnectDevAsync();

        // 1. Create a model line via dev_write_probe, then undo it via undo_action.
        string createCallId = "undo-create-" + Guid.NewGuid().ToString("N");
        ToolCallResult created = await CallRevitToolAsync(devSession, DevWriteProbeTool, createCallId, new Dictionary<string, object?>
        {
            ["createModelLine"] = true,
        });
        created.IsError.Should().BeFalse(created.Content[0].Text);

        long createdLineId;
        using (JsonDocument doc = JsonDocument.Parse(created.Content[0].Text!))
        {
            JsonElement data = doc.RootElement.GetProperty("data");
            data.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();
            data.GetProperty("undo").GetProperty("callId").GetString().Should().Be(createCallId);
            createdLineId = data.GetProperty("data").GetProperty("modelLine").GetProperty("id").GetInt64();
        }

        // Dry run of undo_action leaves created element intact.
        ToolCallResult dryUndo = await CallRevitToolAsync(devSession, "undo_action", "undo-dry-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
        {
            ["callId"] = createCallId,
            ["dryRun"] = true,
        });
        dryUndo.IsError.Should().BeFalse(dryUndo.Content[0].Text);

        // Real undo deletes the created model line.
        ToolCallResult realUndo = await CallRevitToolAsync(devSession, "undo_action", "undo-real-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
        {
            ["callId"] = createCallId,
        }, explicitKey: false);
        realUndo.IsError.Should().BeFalse(realUndo.Content[0].Text);

        ToolCallResult getAfterUndo = await CallRevitToolAsync(devSession, "get_element", "check-gone-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
        {
            ["id"] = createdLineId,
        });
        getAfterUndo.IsError.Should().BeTrue("created element must be gone after undo_action");

        // The same undo repeated without a key within 60 s is an idempotent retry: the first result is replayed.
        ToolCallResult repeatedUndo = await CallRevitToolAsync(devSession, "undo_action", "undo-repeat-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
        {
            ["callId"] = createCallId,
        }, explicitKey: false);
        repeatedUndo.IsError.Should().BeFalse(repeatedUndo.Content[0].Text);
        repeatedUndo.Content[0].Text.Should().Contain("\"replayed\":true");

        // A new undo of the same callId (new idempotency key) must fail with undo_conflict.
        ToolCallResult secondUndo = await CallRevitToolAsync(devSession, "undo_action", "undo-twice-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
        {
            ["callId"] = createCallId,
            ["idempotencyKey"] = "undo-twice-" + Guid.NewGuid().ToString("N"),
        });
        secondUndo.IsError.Should().BeTrue(secondUndo.Content[0].Text);
        secondUndo.Content[0].Text.Should().Contain(ErrorCodes.UndoConflict);

        // 2. Rename a level via dev_write_probe, then undo -> original name restored.
        ToolCallResult levelsRaw = await CallRevitToolAsync(devSession, "list_levels", "levels-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>());
        using JsonDocument levelsDoc = JsonDocument.Parse(levelsRaw.Content[0].Text!);
        JsonElement lastLevel = levelsDoc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Last();
        long levelId = lastLevel.GetProperty("element").GetProperty("id").GetInt64();
        string originalName = lastLevel.GetProperty("name").GetString()!;

        string renameCallId = "undo-rename-" + Guid.NewGuid().ToString("N");
        ToolCallResult renamed = await CallRevitToolAsync(devSession, DevWriteProbeTool, renameCallId, new Dictionary<string, object?>
        {
            ["createModelLine"] = false,
            ["levelId"] = levelId,
            ["newLevelName"] = originalName + " TEMP",
        });
        renamed.IsError.Should().BeFalse(renamed.Content[0].Text);

        ToolCallResult undoRename = await CallRevitToolAsync(devSession, "undo_action", "undo-rename-apply-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
        {
            ["callId"] = renameCallId,
        });
        undoRename.IsError.Should().BeFalse(undoRename.Content[0].Text);

        // 3. Rename again, then simulate a user change in between -> undo_conflict.
        string conflictCallId = "undo-conflict-src-" + Guid.NewGuid().ToString("N");
        try
        {
            ToolCallResult renamed2 = await CallRevitToolAsync(devSession, DevWriteProbeTool, conflictCallId, new Dictionary<string, object?>
            {
                ["createModelLine"] = false,
                ["levelId"] = levelId,
                ["newLevelName"] = originalName + " STEP1",
            });
            renamed2.IsError.Should().BeFalse(renamed2.Content[0].Text);

            _ = await devSession.Connection.SendRequestAsync(
                MutateLevelMethod,
                ParseJson(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["action"] = "modify",
                    ["id"] = levelId,
                    ["name"] = originalName + " USER",
                })),
                TestContext.Current.CancellationToken);

            ToolCallResult conflicted = await CallRevitToolAsync(devSession, "undo_action", "undo-conflict-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
            {
                ["callId"] = conflictCallId,
            });
            conflicted.IsError.Should().BeTrue();
            conflicted.Content[0].Text.Should().Contain(ErrorCodes.UndoConflict);
        }
        finally
        {
            _ = await devSession.Connection.SendRequestAsync(
                MutateLevelMethod,
                ParseJson(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["action"] = "modify",
                    ["id"] = levelId,
                    ["name"] = originalName,
                })),
                TestContext.Current.CancellationToken);
        }

        // 4. Create then delete a line via delete_elements -> undo_action on the delete call must return undo_conflict.
        ToolCallResult line2 = await CallRevitToolAsync(devSession, DevWriteProbeTool, "del-src-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
        {
            ["createModelLine"] = true,
        });
        long line2Id;
        using (JsonDocument doc = JsonDocument.Parse(line2.Content[0].Text!))
        {
            line2Id = doc.RootElement.GetProperty("data").GetProperty("data").GetProperty("modelLine").GetProperty("id").GetInt64();
        }

        string deleteCallId = "del-call-" + Guid.NewGuid().ToString("N");
        ToolCallResult deleted = await CallRevitToolAsync(devSession, "delete_elements", deleteCallId, new Dictionary<string, object?>
        {
            ["ids"] = new[] { line2Id },
            ["confirm"] = true,
        });
        deleted.IsError.Should().BeFalse(deleted.Content[0].Text);

        ToolCallResult undoDelete = await CallRevitToolAsync(devSession, "undo_action", "undo-del-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
        {
            ["callId"] = deleteCallId,
        });
        undoDelete.IsError.Should().BeTrue();
        undoDelete.Content[0].Text.Should().Contain(ErrorCodes.UndoConflict);
    }

    private static async Task<ToolCallResult> CallRevitToolAsync(
        ClientSession session,
        string tool,
        string callId,
        Dictionary<string, object?> arguments,
        bool explicitKey = true)
    {
        // Each call gets its own idempotency key unless the test checks the implicit key (same arguments within 60 s).
        if (explicitKey && !arguments.ContainsKey("idempotencyKey") && tool != "get_element" && tool != "list_levels")
        {
            arguments["idempotencyKey"] = callId;
        }

        JsonElement argsJson = ParseJson(JsonSerializer.Serialize(arguments));
        JsonElement callParams = JsonSerializer.SerializeToElement(
            new ToolCallParams(tool, argsJson, callId, "BIMproxy.IntegrationTests"),
            ContractsJsonContext.Default.ToolCallParams);
        JsonElement raw = await session.Connection.SendRequestAsync(
            IpcProtocol.ToolsCallMethod,
            callParams,
            TestContext.Current.CancellationToken);
        return raw.Deserialize(ContractsJsonContext.Default.ToolCallResult)!;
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
}
