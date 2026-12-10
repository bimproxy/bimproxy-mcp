// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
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
/// Revit 2027 integration tests for the "Keep / Undo all" badge: the pill state is read through the Debug-only
/// <c>bimproxy/dev/overlay</c> method, the set through <c>bimproxy/dev/pending</c>. The writes create levels with unique names, so
/// the open document is the only fixture; every test leaves the model as it found it.
/// </summary>
public sealed class PendingBadgeInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string OverlayMethod = IpcProtocol.DevMethodPrefix + "overlay";
    private const string PendingMethod = IpcProtocol.DevMethodPrefix + "pending";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private static readonly TimeSpan PillTimeout = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task One_write_shows_the_pending_pill_and_keep_empties_the_set_and_hides_the_pill()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = await ActiveDocumentIdAsync(client);
        await KeepAsync(dev, documentId);
        (await WaitForPillAsync(dev, kind: string.Empty, PillTimeout)).GetProperty("pillVisible").GetBoolean().Should().BeFalse("nothing is pending yet");
        string before = await LevelsAsync(client);

        try
        {
            _ = await CreateLevelAsync(client, 930.0);

            JsonElement pending = await WaitForPillAsync(dev, kind: "Pending", PillTimeout);
            pending.GetProperty("pillKind").GetString().Should().Be("Pending", "a write the user has not kept shows the Pending pill");
            pending.GetProperty("pillLabel").GetString().Should().Contain("1", "one change is pending");
            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(1);

            // Keep, through the debug path of the pending set (the same engine call as the badge's Keep button).
            _ = await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"), Ct);

            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(0, "Keep empties the set");
            JsonElement none = await WaitForPillAsync(dev, kind: string.Empty, PillTimeout);
            none.GetProperty("pillVisible").GetBoolean().Should().BeFalse("the pill state is 'none' once the set is empty");
            none.GetProperty("pillKind").GetString().Should().BeEmpty();
            (await LevelsAsync(client)).Should().NotBe(before, "Keep leaves the change in the model");
        }
        finally
        {
            await RestoreAsync(client, dev, documentId, before);
        }
    }

    [Fact]
    public async Task Two_writes_then_undo_all_leave_the_model_as_before_and_the_pill_goes_away()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = await ActiveDocumentIdAsync(client);
        await KeepAsync(dev, documentId);
        string before = await LevelsAsync(client);

        try
        {
            _ = await CreateLevelAsync(client, 940.0);
            _ = await CreateLevelAsync(client, 941.0);

            JsonElement pending = await WaitForPillAsync(dev, kind: "Pending", PillTimeout, labelPart: "2");
            pending.GetProperty("pillKind").GetString().Should().Be("Pending");
            pending.GetProperty("pillLabel").GetString().Should().Contain("2", "two changes are pending");
            (await LevelsAsync(client)).Should().NotBe(before);

            // Undo all: the call the badge's button makes (IUndoActionRunner.UndoPendingAsync), through the tool that wraps it.
            JsonElement undone = await CallAsync(client, "undo_action", Args(("scope", "pending"), ("confirm", true)));
            undone.GetProperty("data").GetProperty("data").GetProperty("undoneCalls").GetInt32().Should().Be(2);

            (await LevelsAsync(client)).Should().Be(before, "same levels, same names, same elevations as before the first write");
            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(0);
            (await WaitForPillAsync(dev, kind: string.Empty, PillTimeout)).GetProperty("pillVisible").GetBoolean()
                .Should().BeFalse("nothing is pending after Undo all");
        }
        finally
        {
            await RestoreAsync(client, dev, documentId, before);
        }
    }

    [Fact]
    public async Task A_set_with_a_deletion_shows_the_pill_without_undo_all_and_keep_still_empties_it()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = await ActiveDocumentIdAsync(client);
        await KeepAsync(dev, documentId);
        string before = await LevelsAsync(client);

        try
        {
            JsonElement created = await CreateLevelAsync(client, 950.0);
            long id = created.GetProperty("data").GetProperty("created")[0].GetProperty("id").GetInt64();
            _ = await CallAsync(client, "delete_elements", Args(("ids", new[] { id }), ("confirm", true)));

            // The pill still shows a set (a deletion cannot be undone together: the badge offers Keep only).
            JsonElement shown = await WaitForPillAsync(dev, kind: "Attention", PillTimeout);
            shown.GetProperty("pillVisible").GetBoolean().Should().BeTrue();
            (await PendingAsync(dev, documentId)).GetProperty("canUndoAll").GetBoolean().Should().BeFalse();

            _ = await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"), Ct);
            (await WaitForPillAsync(dev, kind: string.Empty, PillTimeout)).GetProperty("pillVisible").GetBoolean().Should().BeFalse();
        }
        finally
        {
            await RestoreAsync(client, dev, documentId, before);
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs)
    {
        var arguments = pairs.ToDictionary(p => p.Key, p => p.Value);
        arguments["idempotencyKey"] = "test-badge-" + Guid.NewGuid().ToString("N");
        return arguments;
    }

    private static async Task<JsonElement> CreateLevelAsync(McpClient client, double elevationMetres) =>
        await CallAsync(client, "create_level", Args(("name", "Badge " + Guid.NewGuid().ToString("N")[..8]), ("elevation", elevationMetres), ("createFloorPlan", false)));

    private static async Task<string> ActiveDocumentIdAsync(McpClient client)
    {
        JsonElement listing = await CallAsync(client, "list_documents", new());
        return listing.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(d => d.GetProperty("isActive").GetBoolean())
            .GetProperty("documentId").GetString()!;
    }

    /// <summary>The levels as one comparable string: id, name and elevation of each, sorted by id.</summary>
    private static async Task<string> LevelsAsync(McpClient client)
    {
        JsonElement levels = await CallAsync(client, "list_levels", new());
        return string.Join(
            "|",
            levels.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(l => l.GetProperty("element").GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)
                    + ":" + l.GetProperty("name").GetRawText()
                    + ":" + l.GetProperty("elevation").GetDouble().ToString("R", CultureInfo.InvariantCulture))
                .OrderBy(s => s, StringComparer.Ordinal));
    }

    private static IEnumerable<long> LevelIds(string levels) =>
        levels.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(s => long.Parse(s.Split(':')[0], CultureInfo.InvariantCulture));

    private static async Task<JsonElement> PendingAsync(ClientSession dev, string documentId) =>
        await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\"}"), Ct);

    /// <summary>Waits until the pill kind is <paramref name="kind"/> (empty: no pill), or the timeout; returns the last state read.</summary>
    /// <summary>
    /// Waits until the pill has the kind (and, when given, a label containing <paramref name="labelPart"/>). The window refreshes the pill
    /// on its own dispatcher, so it can show "Pending" for the first of two writes before it counts the second.
    /// </summary>
    private static async Task<JsonElement> WaitForPillAsync(ClientSession dev, string kind, TimeSpan timeout, string? labelPart = null)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        JsonElement state = await OverlayAsync(dev);
        while ((!string.Equals(state.GetProperty("pillKind").GetString(), kind, StringComparison.Ordinal)
                || (labelPart is not null && !(state.GetProperty("pillLabel").GetString() ?? string.Empty).Contains(labelPart, StringComparison.Ordinal)))
            && DateTime.UtcNow < deadline)
        {
            await Task.Delay(150, Ct);
            state = await OverlayAsync(dev);
        }

        return state;
    }

    private static Task<JsonElement> OverlayAsync(ClientSession dev) =>
        dev.Connection.SendRequestAsync(OverlayMethod, Json("{\"action\":\"state\"}"), Ct);

    /// <summary>Puts the model back (deletes the levels the test left, keeps the set) and saves the work copy so that stop-revit.ps1 can close Revit.</summary>
    private static async Task RestoreAsync(McpClient client, ClientSession dev, string documentId, string before)
    {
        string now = await LevelsAsync(client);
        if (!string.Equals(now, before, StringComparison.Ordinal))
        {
            foreach (long id in LevelIds(now).Except(LevelIds(before)))
            {
                _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"delete\",\"id\":" + id.ToString(CultureInfo.InvariantCulture) + "}"), Ct);
            }
        }

        _ = await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"), Ct);
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);
    }

    private static async Task KeepAsync(ClientSession dev, string documentId)
    {
        _ = await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"), Ct);
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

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
}
