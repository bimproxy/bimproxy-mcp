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
/// End-to-end Revit 2027 integration tests for <c>BimproxyFailureHandler</c>:
/// allow-listed warning is deleted and returned as <c>revit_warning</c>; blocking error rolls back with <c>revit_failure</c>.
/// </summary>
public sealed class WriteFailuresInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string DevWriteProbeTool = "dev_write_probe";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string UndoLastMethod = IpcProtocol.DevMethodPrefix + "undoLast";

    [Fact]
    public async Task Overlapping_walls_succeed_with_revit_warning_and_blocking_failure_rolls_back()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        using ClientSession devSession = await ConnectDevAsync();
        await SaveWorkingCopyAsync(devSession);

        bool needsUndo = false;
        try
        {
            // 1. Overlapping walls trigger an allow-listed warning (WallsOverlap) -> deleted and returned as revit_warning.
            ToolCallResult warnResult = await CallRevitToolAsync(devSession, DevWriteProbeTool, "warn-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
            {
                ["createModelLine"] = false,
                ["createDuplicateWalls"] = true,
            });
            warnResult.IsError.Should().BeFalse(warnResult.Content[0].Text);
            needsUndo = true;

            using (JsonDocument warnDoc = JsonDocument.Parse(warnResult.Content[0].Text!))
            {
                string[] codes = warnDoc.RootElement.GetProperty("warnings").EnumerateArray()
                    .Select(w => w.GetProperty("code").GetString()!)
                    .ToArray();
                codes.Should().Contain("revit_warning");
            }

            await devSession.Connection.SendRequestAsync(UndoLastMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
            needsUndo = false;
            await SaveWorkingCopyAsync(devSession);

            // 2. Blocking failure rolls back the transaction and returns structured revit_failure leaving model unmodified.
            ToolCallResult failResult = await CallRevitToolAsync(devSession, DevWriteProbeTool, "fail-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
            {
                ["createModelLine"] = true,
                ["triggerBlockingFailure"] = true,
            });
            failResult.IsError.Should().BeTrue();
            using (JsonDocument failDoc = JsonDocument.Parse(failResult.Content[0].Text!))
            {
                JsonElement error = failDoc.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be("revit_failure");
                error.GetProperty("details").GetProperty("severity").GetString().Should().BeOneOf(["Error", "DocumentCorruption"], "a blocking failure is never a warning");
            }

            JsonElement statusRaw = await devSession.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
            HostStatusResult status = statusRaw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
            status.Documents.Single(d => d.IsActive).IsModified.Should().BeFalse();
        }
        finally
        {
            if (needsUndo)
            {
                await devSession.Connection.SendRequestAsync(UndoLastMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static async Task<ToolCallResult> CallRevitToolAsync(
        ClientSession session,
        string tool,
        string callId,
        Dictionary<string, object?> arguments)
    {
        JsonElement argsJson = ParseJson(JsonSerializer.Serialize(arguments));
        JsonElement callParams = JsonSerializer.SerializeToElement(
            new ToolCallParams(tool, argsJson, callId, "BIMproxy.IntegrationTests"),
            ContractsJsonContext.Default.ToolCallParams);
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.ToolsCallMethod, callParams, TestContext.Current.CancellationToken);
        return raw.Deserialize(ContractsJsonContext.Default.ToolCallResult)!;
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
}
