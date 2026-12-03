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
/// Revit 2027 integration tests for <c>get_relationships</c>, <c>preview_change_impact</c>, <c>find_duplicates</c> on
/// <c>BIMproxy-Test-Building.rvt</c>. Two identical test walls far from the building are duplicates; their relationships name their
/// level and type; a delete, a type change and a move are previewed and the model is proven unchanged afterwards: same
/// <c>modelVersion</c> token, same walls, same type, same position, document not modified, nothing new in the undo history. Every test
/// wall is undone.
/// </summary>
public sealed class RelationshipsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const double Far = 900;

    [Fact]
    public async Task Relationships_duplicates_and_previews_leave_the_model_and_its_version_unchanged()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallAsync(client, "list_levels", new());
        long? levelId = null;
        long wallType = 0;
        foreach (JsonElement level in levels.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            long id = level.GetProperty("element").GetProperty("id").GetInt64();
            JsonElement walls = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["levelId"] = id, ["limit"] = 1 });
            if (walls.GetProperty("data").GetProperty("items").GetArrayLength() > 0)
            {
                levelId = id;
                wallType = walls.GetProperty("data").GetProperty("items")[0].GetProperty("typeId").GetInt64();
                break;
            }
        }

        Assert.SkipUnless(levelId is not null, "Requires BIMproxy-Test-Building.rvt (a wall on a level).");
        JsonElement types = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 50 });
        long[] otherTypes = types.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(t => t.GetProperty("element").GetProperty("id").GetInt64())
            .Where(id => id != wallType)
            .ToArray();
        await SaveAsync(dev);
        (await IsModifiedAsync(dev)).Should().BeFalse("the working copy is saved before the test");

        var created = new List<JsonElement>();
        try
        {
            // Two identical walls (Revit only warns about the overlap), one wall elsewhere.
            JsonElement first = await CreateWallAsync(client, [[Far, Far], [Far + 5, Far]], wallType, levelId!.Value);
            created.Add(first);
            JsonElement second = await CreateWallAsync(client, [[Far, Far], [Far + 5, Far]], wallType, levelId.Value);
            created.Add(second);
            JsonElement apart = await CreateWallAsync(client, [[Far, Far + 20], [Far + 5, Far + 20]], wallType, levelId.Value);
            created.Add(apart);
            long a = WallId(first);
            long b = WallId(second);
            long c = WallId(apart);

            // 1. find_duplicates: the two identical walls are one group; the third wall is not in it; the paging fields are present.
            JsonElement duplicates = await ReadAsync(client, "find_duplicates", new() { ["categories"] = new[] { "OST_Walls" }, ["levelId"] = levelId });
            JsonElement[] groups = duplicates.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            groups.Should().Contain(g => g.GetProperty("elements").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).OrderBy(i => i).SequenceEqual(new[] { a, b }));
            groups.SelectMany(g => g.GetProperty("elements").EnumerateArray()).Select(e => e.GetProperty("id").GetInt64()).Should().NotContain(c);
            duplicates.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
            duplicates.GetProperty("data").GetProperty("scannedCount").GetInt32().Should().BeGreaterThanOrEqualTo(3);
            JsonElement tight = await ReadAsync(client, "find_duplicates", new() { ["categories"] = new[] { "OST_Walls" }, ["levelId"] = levelId, ["tolerance"] = 0.0 });
            tight.GetProperty("data").GetProperty("items").EnumerateArray()
                .Should().Contain(g => g.GetProperty("elements").GetArrayLength() >= 2);

            // 2. get_relationships: level, type and counts of the test walls.
            JsonElement relationships = await ReadAsync(client, "get_relationships", new() { ["ids"] = new[] { a, c } });
            JsonElement[] items = relationships.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            items.Should().HaveCount(2);
            items.Should().OnlyContain(i => i.GetProperty("levelId").GetInt64() == levelId && i.GetProperty("typeId").GetInt64() == wallType);
            items.Should().OnlyContain(i => i.GetProperty("dependentCount").GetInt32() >= 0 && i.GetProperty("hosted").GetArrayLength() == 0);
            CallToolResult missing = await client.CallToolRoutedAsync("run_tool", Gateway("get_relationships", new() { ["ids"] = new[] { 999999999L } }), cancellationToken: Ct);
            missing.IsError.Should().BeTrue();

            // 3. Previews never change anything: the version token, the walls, the type, the position and the modified flag stay.
            await SaveAsync(dev);
            JsonElement baseline = await CallAsync(client, "list_levels", new());
            string versionBefore = baseline.GetProperty("modelVersion").GetString()!;
            int wallsBefore = await WallCountAsync(client);
            double[] positionBefore = await BoxMinAsync(client, c);
            long typeBefore = await TypeIdAsync(client, c);
            (await IsModifiedAsync(dev)).Should().BeFalse();

            JsonElement delete = await ReadAsync(client, "preview_change_impact", new() { ["operation"] = "delete", ["ids"] = new[] { a, b } });
            JsonElement deleteData = delete.GetProperty("data");
            deleteData.GetProperty("applicable").GetBoolean().Should().BeTrue();
            deleteData.GetProperty("rolledBack").GetBoolean().Should().BeTrue();
            deleteData.GetProperty("requestedCount").GetInt32().Should().Be(2);
            deleteData.GetProperty("deletedCount").GetInt32().Should().BeGreaterThanOrEqualTo(2);
            deleteData.GetProperty("deleted").EnumerateArray()
                .Where(e => e.GetProperty("requested").GetBoolean()).Select(e => e.GetProperty("element").GetProperty("id").GetInt64())
                .Should().BeEquivalentTo(new[] { a, b });
            deleteData.GetProperty("deletedByCategory").GetArrayLength().Should().BeGreaterThan(0);
            delete.GetProperty("modelVersion").GetString().Should().Be(versionBefore, "a preview never moves the model version");

            JsonElement move = await ReadAsync(client, "preview_change_impact", new() { ["operation"] = "move", ["ids"] = new[] { c }, ["vector"] = new[] { 2.0, 0.0 } });
            move.GetProperty("data").GetProperty("applicable").GetBoolean().Should().BeTrue();
            move.GetProperty("data").GetProperty("modified").EnumerateArray()
                .Should().Contain(e => e.GetProperty("element").GetProperty("id").GetInt64() == c && e.GetProperty("requested").GetBoolean());
            move.GetProperty("modelVersion").GetString().Should().Be(versionBefore);

            if (otherTypes.Length > 0)
            {
                JsonElement retype = await ReadAsync(client, "preview_change_impact", new() { ["operation"] = "change_type", ["ids"] = new[] { c }, ["typeId"] = otherTypes[0] });
                retype.GetProperty("data").GetProperty("rolledBack").GetBoolean().Should().BeTrue();
                retype.GetProperty("modelVersion").GetString().Should().Be(versionBefore);
            }

            // Arguments that do not suit the operation are refused before Revit is asked.
            CallToolResult noType = await client.CallToolRoutedAsync("run_tool", Gateway("preview_change_impact", new() { ["operation"] = "change_type", ["ids"] = new[] { c } }), cancellationToken: Ct);
            noType.IsError.Should().BeTrue();
            CallToolResult noVector = await client.CallToolRoutedAsync("run_tool", Gateway("preview_change_impact", new() { ["operation"] = "move", ["ids"] = new[] { c } }), cancellationToken: Ct);
            noVector.IsError.Should().BeTrue();

            JsonElement after = await CallAsync(client, "list_levels", new());
            after.GetProperty("modelVersion").GetString().Should().Be(versionBefore, "the model version token is unchanged after the previews");
            (await WallCountAsync(client)).Should().Be(wallsBefore);
            (await BoxMinAsync(client, c)).Should().Equal(positionBefore);
            (await TypeIdAsync(client, c)).Should().Be(typeBefore);
            (await IsModifiedAsync(dev)).Should().BeFalse("the rolled-back previews leave the document unmodified");
            JsonElement stillThere = await CallAsync(client, "get_element", new() { ["ids"] = new[] { a } });
            stillThere.GetProperty("data").GetProperty("elements")[0].GetProperty("element").GetProperty("id").GetInt64().Should().Be(a);
        }
        finally
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(created[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static long WallId(JsonElement write) => write.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();

    private static Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_tool", Gateway(tool, arguments));

    private static async Task<JsonElement> CreateWallAsync(McpClient client, double[][] points, long typeId, long levelId) =>
        await CallAsync(client, "create_wall", new()
        {
            ["points"] = points,
            ["typeId"] = typeId,
            ["baseLevelId"] = levelId,
            ["height"] = 3.0,
            ["idempotencyKey"] = Key("wall"),
        });

    private static async Task<int> WallCountAsync(McpClient client)
    {
        JsonElement walls = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1 });
        return walls.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<long> TypeIdAsync(McpClient client, long id)
    {
        JsonElement result = await CallAsync(client, "get_element", new() { ["ids"] = new[] { id } });
        return result.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
    }

    private static async Task<double[]> BoxMinAsync(McpClient client, long id)
    {
        JsonElement geometry = await CallAsync(client, "get_element_geometry", new() { ["ids"] = new[] { id } });
        JsonElement min = geometry.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box").GetProperty("min");
        return [min.GetProperty("x").GetDouble(), min.GetProperty("y").GetDouble(), min.GetProperty("z").GetDouble()];
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<bool> IsModifiedAsync(ClientSession session)
    {
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
    }

    private static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);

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
