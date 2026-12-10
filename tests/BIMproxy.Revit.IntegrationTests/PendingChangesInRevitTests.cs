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
/// Revit 2027 integration tests for the pending set of the AI's writes (ADR 0032): the four cases of the gate, plus
/// the undo of one call that takes its entry out of the set, and the dry run of Undo all. The writes create and rename levels
/// with unique names, so the open document is the only fixture; every test leaves the model as it found it.
/// </summary>
public sealed class PendingChangesInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string PendingMethod = IpcProtocol.DevMethodPrefix + "pending";
    private const string CircuitBreakerMethod = IpcProtocol.DevMethodPrefix + "circuitBreaker";

    [Fact]
    public async Task Three_writes_then_one_undo_all_leave_the_model_identical_and_the_set_empty()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = await ActiveDocumentIdAsync(client);
        await KeepAsync(dev, documentId);
        string before = await LevelsAsync(client);
        try
        {
            string[] calls =
            [
                UndoId(await CreateLevelAsync(client, 900.0)),
            UndoId(await CreateLevelAsync(client, 901.0)),
            UndoId(await CreateLevelAsync(client, 902.0)),
        ];
            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(3);
            (await LevelsAsync(client)).Should().NotBe(before);

            JsonElement undone = await CallAsync(client, "undo_action", Args(("scope", "pending"), ("confirm", true)));
            undone.GetProperty("data").GetProperty("data").GetProperty("undoneCalls").GetInt32().Should().Be(3);

            (await LevelsAsync(client)).Should().Be(before, "same levels, same names, same elevations as before the first write");
            await KeepAsync(dev, documentId);
            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(0);
            foreach (string call in calls)
            {
                (await TryCallAsync(client, "undo_action", Args(("callId", call), ("confirm", true)))).Code.Should().Be("undo_conflict", "each record is marked undone");
            }
        }
        finally
        {
            await RestoreAsync(client, dev, documentId, before);
        }
    }

    [Fact]
    public async Task A_change_of_the_user_on_a_touched_element_refuses_the_whole_undo()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = await ActiveDocumentIdAsync(client);
        await KeepAsync(dev, documentId);
        string before = await LevelsAsync(client);
        try
        {
            JsonElement first = await CreateLevelAsync(client, 910.0);
            _ = await CreateLevelAsync(client, 911.0);
            _ = await CreateLevelAsync(client, 912.0);
            long firstId = first.GetProperty("data").GetProperty("created")[0].GetProperty("id").GetInt64();
            string afterWrites = await LevelsAsync(client);

            // The user renames one of the levels by hand (a transaction that is not BIMproxy's).
            _ = await dev.Connection.SendRequestAsync(
                MutateLevelMethod,
                Json("{\"action\":\"modify\",\"id\":" + firstId.ToString(CultureInfo.InvariantCulture) + ",\"name\":\"User " + Guid.NewGuid().ToString("N")[..6] + "\",\"transactionName\":\"Rename level\"}"),
                Ct);
            string afterUser = await LevelsAsync(client);

            (string? code, string text) = await TryCallAsync(client, "undo_action", Args(("scope", "pending"), ("confirm", true)));
            code.Should().Be("undo_conflict");
            text.Should().Contain(firstId.ToString(CultureInfo.InvariantCulture), "the refusal names the element");
            (await LevelsAsync(client)).Should().Be(afterUser, "nothing changed");
            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(3, "a refused undo keeps the set");

            // Clean up: the three levels are deleted directly, and the set is kept.
            foreach (long id in LevelIds(afterUser).Except(LevelIds(before)))
            {
                _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"delete\",\"id\":" + id.ToString(CultureInfo.InvariantCulture) + "}"), Ct);
            }

            await KeepAsync(dev, documentId);
            (await LevelsAsync(client)).Should().Be(before);
            afterWrites.Should().NotBe(before);
        }
        finally
        {
            await RestoreAsync(client, dev, documentId, before);
        }
    }

    [Fact]
    public async Task Two_writes_on_the_same_element_are_undone_together()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = await ActiveDocumentIdAsync(client);
        await KeepAsync(dev, documentId);
        string before = await LevelsAsync(client);
        try
        {
            JsonElement created = await CreateLevelAsync(client, 920.0);
            long id = created.GetProperty("data").GetProperty("created")[0].GetProperty("id").GetInt64();
            _ = await CallAsync(client, "modify_level", Args(("id", id), ("name", "Renamed " + Guid.NewGuid().ToString("N")[..6])));

            JsonElement undone = await CallAsync(client, "undo_action", Args(("scope", "pending"), ("confirm", true)));
            undone.GetProperty("data").GetProperty("data").GetProperty("undoneCalls").GetInt32().Should().Be(2);
            (await LevelsAsync(client)).Should().Be(before, "a change made by the set itself is not a conflict");
            await KeepAsync(dev, documentId);
        }
        finally
        {
            await RestoreAsync(client, dev, documentId, before);
        }
    }

    [Fact]
    public async Task A_set_with_a_deletion_cannot_be_undone_together_and_keep_empties_it()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = await ActiveDocumentIdAsync(client);
        await KeepAsync(dev, documentId);
        string before = await LevelsAsync(client);
        try
        {
            JsonElement created = await CreateLevelAsync(client, 930.0);
            long id = created.GetProperty("data").GetProperty("created")[0].GetProperty("id").GetInt64();
            _ = await CallAsync(client, "delete_elements", Args(("ids", new[] { id }), ("confirm", true)));

            JsonElement state = await PendingAsync(dev, documentId);
            state.GetProperty("canUndoAll").GetBoolean().Should().BeFalse();
            state.GetProperty("blockedReason").GetString().Should().Be("ContainsDeletions");

            (await TryCallAsync(client, "undo_action", Args(("scope", "pending"), ("confirm", true)))).Code.Should().Be("undo_conflict");

            _ = await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"), Ct);
            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(0);
        }
        finally
        {
            await RestoreAsync(client, dev, documentId, before);
        }
    }

    [Fact]
    public async Task An_undo_by_call_id_takes_its_entry_out_and_a_dry_run_of_undo_all_changes_nothing()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = await ActiveDocumentIdAsync(client);
        await KeepAsync(dev, documentId);
        string before = await LevelsAsync(client);
        try
        {
            _ = await CreateLevelAsync(client, 940.0);
            JsonElement second = await CreateLevelAsync(client, 941.0);
            _ = await CreateLevelAsync(client, 942.0);

            JsonElement dry = await CallAsync(client, "undo_action", Args(("scope", "pending"), ("dryRun", true)));
            dry.GetProperty("data").GetProperty("summary").GetString().Should().Contain("Undo 3 pending action(s)");
            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(3, "a dry run changes nothing");

            // The last write is undone by its call id: its entry leaves the set.
            string last = (await PendingAsync(dev, documentId)).GetProperty("callIds").EnumerateArray().Last().GetString()!;
            _ = await CallAsync(client, "undo_action", Args(("callId", last), ("confirm", true)));
            (await PendingAsync(dev, documentId)).GetProperty("actionCount").GetInt32().Should().Be(2);
            second.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString().Should().NotBeNullOrEmpty();

            _ = await CallAsync(client, "undo_action", Args(("scope", "pending"), ("confirm", true)));
            (await LevelsAsync(client)).Should().Be(before);
            await KeepAsync(dev, documentId);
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
        arguments["idempotencyKey"] = "test-pending-" + Guid.NewGuid().ToString("N");
        return arguments;
    }

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static async Task<JsonElement> CreateLevelAsync(McpClient client, double elevationMetres) =>
        await CallAsync(client, "create_level", Args(("name", "Pending " + Guid.NewGuid().ToString("N")[..8]), ("elevation", elevationMetres), ("createFloorPlan", false)));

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

    /// <summary>
    /// Puts the model back whatever happened in the test (deletes the levels it left, keeps the set) and saves the work copy,
    /// so that a failed assertion never leaves the Levels model changed or modified (stop-revit.ps1 would refuse to close it).
    /// </summary>
    private static async Task RestoreAsync(McpClient client, ClientSession dev, string documentId, string before)
    {
        // The clean-up reads list_levels once more. The changes the test makes through the dev pipe (as the user would) are not
        // writes of this server, so they do not clear its identical-call history: in the conflict test this read is the fifth
        // identical list_levels in 60 s and the breaker refuses it. The clean-up is not under test, so the breaker is re-armed
        // first (the same path as the Re-arm button), and the test's own reads stay counted as they are.
        _ = await dev.Connection.SendRequestAsync(CircuitBreakerMethod, Json("{\"action\":\"rearm\"}"), Ct);
        foreach (long id in LevelIds(await LevelsAsync(client)).Except(LevelIds(before)))
        {
            _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"delete\",\"id\":" + id.ToString(CultureInfo.InvariantCulture) + "}"), Ct);
        }

        await KeepAsync(dev, documentId);
    }

    private static async Task KeepAsync(ClientSession dev, string documentId)
    {
        _ = await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"), Ct);

        // The work copy is saved, so that stop-revit.ps1 can close Revit after the tests.
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<(string? Code, string Text)> TryCallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().Be(true, tool + " must be refused: " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        string? code = document.RootElement.TryGetProperty("error", out JsonElement error) && error.TryGetProperty("code", out JsonElement c) ? c.GetString() : null;
        return (code, text);
    }

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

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
