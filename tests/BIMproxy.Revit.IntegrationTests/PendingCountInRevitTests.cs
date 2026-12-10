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
/// Revit 2027 integration test for the count of AI changes: one wall is one change. Revit and BIMproxy touch
/// elements that have no category (system data, extensible storage) while a wall is created; they are neither listed in the
/// <c>modified</c> list of the response nor counted by the pending set, and Undo all still removes the wall.
/// </summary>
public sealed class PendingCountInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string PendingMethod = IpcProtocol.DevMethodPrefix + "pending";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string ResetWriteWindowMethod = IpcProtocol.DevMethodPrefix + "resetWriteWindow";

    [Fact]
    public async Task One_wall_is_one_change_two_walls_are_two_and_undo_all_removes_them()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await ModelGuards.SkipUnlessModelHasWallsAsync(dev);
        string documentId = await ActiveDocumentIdAsync(client);
        (long levelId, long wallTypeId) = await ResolveFixtureAsync(client, dev);
        await KeepAsync(dev, documentId);
        int wallsBefore = (await dev.Connection.SendRequestAsync(ListTestWallsMethod, Json("{}"), Ct)).GetProperty("walls").GetArrayLength();
        var created = new List<long>();
        try
        {
            JsonElement first = await CallAsync(client, "create_wall", WallArgs(levelId, wallTypeId, 200.0));
            created.AddRange(CreatedIds(first));
            CreatedIds(first).Should().HaveCount(1);
            foreach (long id in ModifiedIds(first))
            {
                // Whatever Revit touched next to the wall, nothing listed has to be a category-less element.
                JsonElement meta = await CallAsync(client, "get_element", new() { ["ids"] = new[] { id } });
                JsonElement element = meta.GetProperty("data").GetProperty("elements")[0];
                bool hasCategory = element.TryGetProperty("category", out JsonElement category) && category.ValueKind != JsonValueKind.Null;
                hasCategory.Should().BeTrue("element " + id + " has no category: it is internal and must not be listed as an AI change");
            }

            JsonElement state = await PendingAsync(dev, documentId);
            state.GetProperty("actionCount").GetInt32().Should().Be(1);
            state.GetProperty("elementCount").GetInt32().Should().Be(1 + ModifiedIds(first).Count(), "one wall is one change");

            JsonElement second = await CallAsync(client, "create_wall", WallArgs(levelId, wallTypeId, 210.0));
            created.AddRange(CreatedIds(second));
            state = await PendingAsync(dev, documentId);
            state.GetProperty("actionCount").GetInt32().Should().Be(2);
            state.GetProperty("elementCount").GetInt32().Should().Be(2 + ModifiedIds(first).Concat(ModifiedIds(second)).Distinct().Count());

            JsonElement undone = await CallAsync(client, "undo_action", new() { ["scope"] = "pending", ["confirm"] = true, ["idempotencyKey"] = Key() });
            undone.GetProperty("data").GetProperty("data").GetProperty("undoneCalls").GetInt32().Should().Be(2);
            (await dev.Connection.SendRequestAsync(ListTestWallsMethod, Json("{}"), Ct)).GetProperty("walls").GetArrayLength().Should().Be(wallsBefore);
            created.Clear();
        }
        finally
        {
            if (created.Count > 0)
            {
                _ = await client.CallToolRoutedAsync(
                    "delete_elements",
                    new Dictionary<string, object?> { ["ids"] = created.ToArray(), ["confirm"] = true, ["idempotencyKey"] = Key() },
                    cancellationToken: Ct);
            }

            _ = await dev.Connection.SendRequestAsync(ResetWriteWindowMethod, Json("{}"), Ct);
            await KeepAsync(dev, documentId);
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Key() => "test-count-" + Guid.NewGuid().ToString("N");

    private static Dictionary<string, object?> WallArgs(long levelId, long wallTypeId, double x) => new()
    {
        ["points"] = new[] { new[] { x, 100.0 }, new[] { x + 5.0, 100.0 } },
        ["typeId"] = wallTypeId,
        ["baseLevelId"] = levelId,
        ["height"] = 3.0,
        ["idempotencyKey"] = Key(),
    };

    private static IEnumerable<long> CreatedIds(JsonElement write) =>
        write.GetProperty("data").GetProperty("created").EnumerateArray().Select(e => e.GetProperty("id").GetInt64());

    private static IEnumerable<long> ModifiedIds(JsonElement write) =>
        write.GetProperty("data").TryGetProperty("modified", out JsonElement modified)
            ? modified.EnumerateArray().Select(e => e.GetProperty("id").GetInt64())
            : [];

    private static async Task<(long LevelId, long WallTypeId)> ResolveFixtureAsync(McpClient client, ClientSession dev)
    {
        JsonElement levels = await CallAsync(client, "list_levels", new());
        long levelId = levels.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement walls = await dev.Connection.SendRequestAsync(ListTestWallsMethod, Json("{}"), Ct);
        long wallId = walls.GetProperty("walls")[0].GetProperty("id").GetInt64();
        JsonElement meta = await CallAsync(client, "get_element", new() { ["ids"] = new[] { wallId } });
        return (levelId, meta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64());
    }

    private static async Task<string> ActiveDocumentIdAsync(McpClient client)
    {
        JsonElement listing = await CallAsync(client, "list_documents", new());
        return listing.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(d => d.GetProperty("isActive").GetBoolean())
            .GetProperty("documentId").GetString()!;
    }

    private static async Task<JsonElement> PendingAsync(ClientSession dev, string documentId) =>
        await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\"}"), Ct);

    private static async Task KeepAsync(ClientSession dev, string documentId)
    {
        _ = await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"), Ct);

        // The work copy is saved, so that stop-revit.ps1 can close Revit after the tests.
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
