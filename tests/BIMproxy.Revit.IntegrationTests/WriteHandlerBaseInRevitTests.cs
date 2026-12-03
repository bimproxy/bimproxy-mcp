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
/// End-to-end Revit 2027 integration tests for <c>RevitWriteHandler</c> using the Debug-only
/// <c>dev_write_probe</c> handler against a working copy of the test model (restored and saved in <c>finally</c>).
/// </summary>
public sealed class WriteHandlerBaseInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string DevWriteProbeTool = "dev_write_probe";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string UndoLastMethod = IpcProtocol.DevMethodPrefix + "undoLast";

    [Fact]
    public async Task Dry_run_leaves_is_modified_model_version_and_model_unchanged()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        // Start from a clean saved state so IsModified is false before dry run.
        await SaveWorkingCopyAsync(devSession);
        bool modifiedBefore = await GetActiveDocumentIsModifiedAsync(devSession);
        modifiedBefore.Should().BeFalse();

        JsonElement levelsBefore = await CallMcpAsync(client, "list_levels", new Dictionary<string, object?>());
        string versionBefore = levelsBefore.GetProperty("modelVersion").GetString()!;
        JsonElement lastLevel = levelsBefore.GetProperty("data").GetProperty("items").EnumerateArray().Last();
        long levelId = lastLevel.GetProperty("element").GetProperty("id").GetInt64();
        string originalName = lastLevel.GetProperty("name").GetString()!;

        string callId = "dryrun-" + Guid.NewGuid().ToString("N");
        ToolCallResult probeResult = await CallRevitToolAsync(devSession, DevWriteProbeTool, callId, new Dictionary<string, object?>
        {
            ["createModelLine"] = true,
            ["levelId"] = levelId,
            ["newLevelName"] = originalName + " DRYRUN",
            ["dryRun"] = true,
            ["modelVersion"] = versionBefore,
        });

        probeResult.IsError.Should().BeFalse(probeResult.Content[0].Text);
        using JsonDocument doc = JsonDocument.Parse(probeResult.Content[0].Text!);
        JsonElement root = doc.RootElement;
        root.GetProperty("modelVersion").GetString().Should().Be(versionBefore);
        JsonElement data = root.GetProperty("data");
        data.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        data.GetProperty("created").GetArrayLength().Should().BeGreaterThan(0);
        data.GetProperty("modified").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).Should().Contain(levelId);
        data.GetProperty("changes").GetArrayLength().Should().Be(1);
        data.GetProperty("changes")[0].GetProperty("field").GetString().Should().Be("name");
        data.GetProperty("changes")[0].GetProperty("before").GetString().Should().Be(originalName);
        data.GetProperty("changes")[0].GetProperty("after").GetString().Should().Be(originalName + " DRYRUN");
        data.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
        data.GetProperty("undo").GetProperty("reason").GetString().Should().Be("dry_run");

        // Verify document remained unmodified, modelVersion unchanged, and level name unchanged.
        bool modifiedAfter = await GetActiveDocumentIsModifiedAsync(devSession);
        modifiedAfter.Should().BeFalse("dry run must leave Document.IsModified unchanged");

        JsonElement levelsAfter = await CallMcpAsync(client, "list_levels", new Dictionary<string, object?>());
        levelsAfter.GetProperty("modelVersion").GetString().Should().Be(versionBefore);
        string actualNameAfter = levelsAfter.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(l => l.GetProperty("element").GetProperty("id").GetInt64() == levelId)
            .GetProperty("name").GetString()!;
        actualNameAfter.Should().Be(originalName);
    }

    [Fact]
    public async Task Real_write_assimilates_into_one_undo_entry_and_stale_version_or_apply_exception_is_refused()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();
        await ModelGuards.SkipUnlessModelHasWallsAsync(devSession); // dev undoLast does not run on the MEP model

        await SaveWorkingCopyAsync(devSession);

        JsonElement levelsBefore = await CallMcpAsync(client, "list_levels", new Dictionary<string, object?>());
        string versionBefore = levelsBefore.GetProperty("modelVersion").GetString()!;
        JsonElement lastLevel = levelsBefore.GetProperty("data").GetProperty("items").EnumerateArray().Last();
        long levelId = lastLevel.GetProperty("element").GetProperty("id").GetInt64();
        string originalName = lastLevel.GetProperty("name").GetString()!;
        string renamed = originalName + " PROBE";

        bool needsRestore = false;
        try
        {
            // 1. Omitted modelVersion still runs and adds model_version_not_checked warning (test via dry run first).
            ToolCallResult omittedResult = await CallRevitToolAsync(devSession, DevWriteProbeTool, "omit-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
            {
                ["createModelLine"] = true,
                ["dryRun"] = true,
            });
            omittedResult.IsError.Should().BeFalse(omittedResult.Content[0].Text);
            using (JsonDocument omittedDoc = JsonDocument.Parse(omittedResult.Content[0].Text!))
            {
                omittedDoc.RootElement.GetProperty("warnings").EnumerateArray()
                    .Select(w => w.GetProperty("code").GetString())
                    .Should().Contain("model_version_not_checked");
            }

            // 2. Exception after committing first sub-transaction rolls back the whole TransactionGroup.
            ToolCallResult exceptionResult = await CallRevitToolAsync(devSession, DevWriteProbeTool, "boom-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
            {
                ["createModelLine"] = true,
                ["levelId"] = levelId,
                ["newLevelName"] = renamed,
                ["throwAfterFirstTransaction"] = true,
                ["modelVersion"] = versionBefore,
            });
            exceptionResult.IsError.Should().BeTrue();
            exceptionResult.Content[0].Text.Should().Contain("revit_failure");

            JsonElement levelsAfterBoom = await CallMcpAsync(client, "list_levels", new Dictionary<string, object?>());
            levelsAfterBoom.GetProperty("modelVersion").GetString().Should().Be(versionBefore);
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();

            // 3. Real write commits two sub-transactions assimilated into one undo entry named "BIMproxy: dev_write_probe #<callId>".
            string writeCallId = "probe-" + Guid.NewGuid().ToString("N");
            string expectedGroupName = "BIMproxy: dev_write_probe #" + writeCallId;
            ToolCallResult writeResult = await CallRevitToolAsync(devSession, DevWriteProbeTool, writeCallId, new Dictionary<string, object?>
            {
                ["createModelLine"] = true,
                ["levelId"] = levelId,
                ["newLevelName"] = renamed,
                ["modelVersion"] = versionBefore,
            });
            writeResult.IsError.Should().BeFalse(writeResult.Content[0].Text);
            needsRestore = true;

            long createdLineId;
            string versionAfterWrite;
            using (JsonDocument writeDoc = JsonDocument.Parse(writeResult.Content[0].Text!))
            {
                JsonElement root = writeDoc.RootElement;
                versionAfterWrite = root.GetProperty("modelVersion").GetString()!;
                versionAfterWrite.Should().NotBe(versionBefore);
                JsonElement data = root.GetProperty("data");
                data.GetProperty("dryRun").GetBoolean().Should().BeFalse();
                createdLineId = data.GetProperty("data").GetProperty("modelLine").GetProperty("id").GetInt64();
                createdLineId.Should().BeGreaterThan(0);
                data.GetProperty("created").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).Should().Contain(createdLineId);
                data.GetProperty("modified").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).Should().Contain(levelId);
                data.GetProperty("changes").GetArrayLength().Should().Be(1);
                data.GetProperty("changes")[0].GetProperty("before").GetString().Should().Be(originalName);
                data.GetProperty("changes")[0].GetProperty("after").GetString().Should().Be(renamed);
            }

            // 4. Stale modelVersion (using versionBefore after the write) is refused with stale_model_version.
            ToolCallResult staleResult = await CallRevitToolAsync(devSession, DevWriteProbeTool, "stale-" + Guid.NewGuid().ToString("N"), new Dictionary<string, object?>
            {
                ["createModelLine"] = true,
                ["modelVersion"] = versionBefore,
            });
            staleResult.IsError.Should().BeTrue();
            staleResult.Content[0].Text.Should().Contain("stale_model_version");

            // 5. Verify get_changes_since reports the single assimilated transaction group name.
            JsonElement changesSince = await CallMcpAsync(client, "get_changes_since", new Dictionary<string, object?>
            {
                ["modelVersion"] = versionBefore,
            });
            changesSince.GetProperty("data").GetProperty("transactionNames").EnumerateArray()
                .Select(e => e.GetString())
                .Should().Contain(expectedGroupName);

            // 6. Execute ONE Revit native Undo (Ctrl+Z equivalent): it must revert BOTH sub-transactions at once
            //    and report the exact assimilated TransactionGroup name from Revit's undo stack.
            JsonElement undoResult = await devSession.Connection.SendRequestAsync(UndoLastMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
            string[] undoneNames = undoResult.GetProperty("transactionNames").EnumerateArray().Select(e => e.GetString()!).ToArray();
            undoneNames.Should().Contain(expectedGroupName);
            needsRestore = false;

            // Both the level rename and the created model line must be reverted by that single undo.
            JsonElement levelsAfterUndo = await CallMcpAsync(client, "list_levels", new Dictionary<string, object?>());
            string levelNameAfterUndo = levelsAfterUndo.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(l => l.GetProperty("element").GetProperty("id").GetInt64() == levelId)
                .GetProperty("name").GetString()!;
            levelNameAfterUndo.Should().Be(originalName);

            JsonElement lineLookup = await CallMcpAsync(client, "get_element", new Dictionary<string, object?>
            {
                ["ids"] = new[] { createdLineId },
            });
            lineLookup.GetProperty("data").GetProperty("elements").GetArrayLength().Should().Be(0);
        }
        finally
        {
            if (needsRestore)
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

    private static async Task<bool> GetActiveDocumentIsModifiedAsync(ClientSession session)
    {
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session)
    {
        await session.Connection.SendRequestAsync(MutateLevelMethod, ParseJson("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);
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

    private static async Task<JsonElement> CallMcpAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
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
