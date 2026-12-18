// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests of <c>save_document</c> mode <c>enable_worksharing</c> and of <c>open_document</c> with
/// <c>worksets</c> (ADR 0038). They work on a copy of <c>BIMproxy-Test-Plateau.rvt</c> in the test output folder, never on a user
/// file: the copy is opened, made a central model under a new name, closed, opened again detached with chosen worksets, and
/// every file is deleted at the end. The approval click is the dev method <c>bimproxy/dev/approvalMode</c>.
/// </summary>
public sealed class EnableWorksharingInRevitTests
{
    private const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";
    private const string CloseDocumentMethod = IpcProtocol.DevMethodPrefix + "closeDocument";
    private const string ApprovalModeMethod = IpcProtocol.DevMethodPrefix + "approvalMode";
    private const string WorksharingMethod = IpcProtocol.DevMethodPrefix + "worksharing";
    private const string GridsWorkset = "BIMproxy test grids";
    private const string UserWorkset = "BIMproxy test shell";

    [Fact]
    public async Task Enabling_worksharing_is_refused_without_the_setting_and_without_approval_then_runs_and_worksets_can_be_chosen_on_open()
    {
        string? plateau = FindModel("BIMproxy-Test-Plateau.rvt");
        Assert.SkipUnless(plateau is not null, "Requires tests/models/BIMproxy-Test-Plateau.rvt.");
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string original = await ActivePathAsync(dev);
        string temp = Path.Combine(TestInstance.OutputFolder, "bimproxy-enable-ws-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(temp);
        string copy = Path.Combine(temp, "plateau-copy.rvt");
        CopyShared(plateau!, copy);
        string central = Path.Combine(temp, "plateau-central.rvt");
        string previousFolders = (await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct)).GetProperty("folders").GetRawText();
        string originalId = await ActiveDocumentIdAsync(client);

        try
        {
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[{\"alias\":\"wsplay\",\"path\":" + JsonSerializer.Serialize(temp) + ",\"write\":true}]}"), Ct);
            JsonElement opened = await WriteAsync(client, "open_document", new() { ["folder"] = "wsplay", ["path"] = "plateau-copy.rvt" });
            string copyId = opened.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;
            Dictionary<string, object?> Enable(bool dry = false) => new()
            {
                ["documentId"] = copyId,
                ["mode"] = "enable_worksharing",
                ["folder"] = "wsplay",
                ["fileName"] = "plateau-central",
                ["gridsWorksetName"] = GridsWorkset,
                ["worksetName"] = UserWorkset,
                ["confirm"] = true,
                ["dryRun"] = dry,
                ["idempotencyKey"] = "enable-ws-" + Guid.NewGuid().ToString("N"),
            };

            // 1. Setting off (the default): refused, even as a dry run, and the document is untouched.
            await SetCentralActionsAsync(dev, false);
            CallToolResult off = await RawWriteAsync(client, "save_document", Enable());
            off.IsError.Should().BeTrue();
            Text(off).Should().Contain("invalid_arguments").And.Contain("Synchronize with central");
            Text(await RawWriteAsync(client, "save_document", Enable(dry: true))).Should().Contain("Synchronize with central");
            (await WorksharingInfoAsync(dev)).IsWorkshared.Should().BeFalse();

            // 2. Setting on: a dry run reports, the AI's confirm is not enough, a refusal changes nothing.
            await SetCentralActionsAsync(dev, true);
            CallToolResult dry = await RawWriteAsync(client, "save_document", Enable(dry: true));
            dry.IsError.Should().NotBe(true, Text(dry));
            File.Exists(central).Should().BeFalse("a dry run writes nothing");

            Task<CallToolResult> refused = RawWriteAsync(client, "save_document", Enable());
            _ = await WaitForPendingApprovalAsync(dev);
            _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"refuse\"}"), Ct);
            CallToolResult refusedResult = await refused;
            refusedResult.IsError.Should().BeTrue();
            Text(refusedResult).Should().Contain("confirmation_declined");
            File.Exists(central).Should().BeFalse();
            (await WorksharingInfoAsync(dev)).IsWorkshared.Should().BeFalse("a refusal enables nothing");

            // 3. Approved: worksharing is on and the model is saved as the central model under the new name.
            Task<CallToolResult> approved = RawWriteAsync(client, "save_document", Enable());
            _ = await WaitForPendingApprovalAsync(dev);
            _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"approve\"}"), Ct);
            CallToolResult done = await approved;
            done.IsError.Should().NotBe(true, Text(done));
            Text(done).Should().Contain("enable_worksharing").And.NotContain(temp.Replace("\\", "\\\\", StringComparison.Ordinal));
            File.Exists(central).Should().BeTrue();
            (await WorksharingInfoAsync(dev)).IsWorkshared.Should().BeTrue();

            // 4. The central model is closed and opened again detached with a chosen workset.
            _ = await dev.Connection.SendRequestAsync(CloseDocumentMethod, Json("{\"path\":" + JsonSerializer.Serialize(central) + ",\"activatePath\":" + JsonSerializer.Serialize(original) + "}"), Ct);

            // The active document changed (the central model was closed): read the documents so the next write targets the new active one.
            await RefreshDocumentsAsync(client);
            CallToolResult unknown = await RawWriteAsync(client, "open_document", new() { ["folder"] = "wsplay", ["path"] = "plateau-central.rvt", ["worksets"] = new[] { "No such workset" }, ["dryRun"] = true });
            unknown.IsError.Should().BeTrue();
            Text(unknown).Should().Contain("invalid_arguments").And.Contain(UserWorkset, "the names of the file are listed");
            CallToolResult both = await RawWriteAsync(client, "open_document", new() { ["folder"] = "wsplay", ["path"] = "plateau-central.rvt", ["worksets"] = new[] { UserWorkset }, ["openAllWorksets"] = true, ["dryRun"] = true });
            both.IsError.Should().BeTrue();

            await RefreshDocumentsAsync(client);
            JsonElement valid = await WriteAsync(client, "open_document", new() { ["folder"] = "wsplay", ["path"] = "plateau-central.rvt", ["worksets"] = new[] { UserWorkset.ToUpperInvariant() } });
            JsonElement data = valid.GetProperty("data").GetProperty("data");
            data.GetProperty("opened").GetBoolean().Should().BeTrue();
            data.GetProperty("isWorkshared").GetBoolean().Should().BeTrue();
            data.GetProperty("detached").GetBoolean().Should().BeTrue();
        }
        finally
        {
            await SetCentralActionsAsync(dev, false);
            await CloseEveryOtherDocumentAsync(client, originalId);

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            Directory.Delete(temp, recursive: true);
        }
    }

    private static async Task SetCentralActionsAsync(ClientSession dev, bool enabled) =>
        _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"configure\",\"centralActions\":" + (enabled ? "true" : "false") + "}"), Ct);

    private static async Task<(bool IsWorkshared, string Path)> WorksharingInfoAsync(ClientSession dev)
    {
        JsonElement info = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"info\"}"), Ct);
        return (info.GetProperty("isWorkshared").GetBoolean(), info.TryGetProperty("path", out JsonElement p) ? p.GetString() ?? string.Empty : string.Empty);
    }

    internal static async Task<string> ActiveDocumentIdAsync(McpClient client)
    {
        foreach (JsonElement item in (await ListDocumentsAsync(client)).EnumerateArray())
        {
            if (item.GetProperty("isActive").GetBoolean())
            {
                return item.GetProperty("documentId").GetString()!;
            }
        }

        throw new InvalidOperationException("No active document.");
    }

    internal static async Task<JsonElement> ListDocumentsAsync(McpClient client)
    {
        CallToolResult documents = await client.CallToolRoutedAsync("list_documents", new Dictionary<string, object?>(), cancellationToken: Ct);
        documents.IsError.Should().NotBe(true, Text(documents));
        using JsonDocument parsed = JsonDocument.Parse(Text(documents));
        return parsed.RootElement.GetProperty("data").GetProperty("items").Clone();
    }

    // Closes what the test opened, whatever its path (a detached model has none, so the dev close skips it); the inactive
    // ones first, so that the instance ends on the original document.
    internal static async Task CloseEveryOtherDocumentAsync(McpClient client, string originalId)
    {
        for (int pass = 0; pass < 6; pass++)
        {
            var others = new List<(string Id, bool Active)>();
            foreach (JsonElement item in (await ListDocumentsAsync(client)).EnumerateArray())
            {
                string id = item.GetProperty("documentId").GetString()!;
                if (!string.Equals(id, originalId, StringComparison.Ordinal))
                {
                    others.Add((id, item.GetProperty("isActive").GetBoolean()));
                }
            }

            if (others.Count == 0)
            {
                return;
            }

            (string closeId, _) = others.OrderBy(o => o.Active).First();
            _ = await client.CallToolRoutedAsync(
                "close_document",
                new Dictionary<string, object?> { ["documentId"] = closeId, ["discardChanges"] = true, ["confirm"] = true, ["idempotencyKey"] = "enable-ws-close-" + Guid.NewGuid().ToString("N") },
                cancellationToken: Ct);
        }
    }

    private static async Task RefreshDocumentsAsync(McpClient client)
    {
        CallToolResult documents = await client.CallToolRoutedAsync("list_documents", new Dictionary<string, object?>(), cancellationToken: Ct);
        documents.IsError.Should().NotBe(true, Text(documents));
    }

    private static async Task<string> ActivePathAsync(ClientSession dev) => (await WorksharingInfoAsync(dev)).Path;

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = "enable-ws-" + Guid.NewGuid().ToString("N");
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        result.IsError.Should().NotBe(true, tool + ": " + Text(result));
        using JsonDocument document = JsonDocument.Parse(Text(result));
        return document.RootElement.Clone();
    }

    private static Task<CallToolResult> RawWriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct).AsTask();

    private static async Task<JsonElement> WaitForPendingApprovalAsync(ClientSession dev)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            JsonElement status = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"status\"}"), Ct);
            if (status.GetProperty("pendingCount").GetInt32() > 0)
            {
                return status;
            }

            await Task.Delay(300, Ct);
        }

        throw new TimeoutException("No approval card appeared.");
    }

    private static string? FindModel(string name)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "tests", "models", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static void CopyShared(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;
}
