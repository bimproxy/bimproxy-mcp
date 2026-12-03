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
/// Revit 2027 integration tests for toolset <c>materials</c> on <c>BIMproxy-Test-Building.rvt</c>: create, duplicate, modify the
/// colour, set the identity, assign to a layer of a duplicated wall type, paint a face of a wall and take off the walls; every
/// step is undone back to the start. Names are read from the (French) model, never hardcoded.
/// </summary>
public sealed class MaterialsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Create_duplicate_modify_identity_layer_paint_and_takeoff_are_undone_to_the_start()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement walls = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1 });
        Assert.SkipUnless(walls.GetProperty("data").GetProperty("items").GetArrayLength() > 0, "Requires BIMproxy-Test-Building.rvt (a wall).");
        await SaveAsync(dev);

        JsonElement wallItem = walls.GetProperty("data").GetProperty("items")[0];
        long wall = wallItem.GetProperty("element").GetProperty("id").GetInt64();
        long wallType = wallItem.GetProperty("typeId").GetInt64();
        string suffix = Guid.NewGuid().ToString("N")[..6];
        string name = "BIMproxy Materials " + suffix;
        int start = await CountMaterialsAsync(client);
        int typesStart = await CountTypesAsync(client);
        var pending = new List<JsonElement>();

        try
        {
            // 1. Create (a dry run changes nothing), then read the colour back.
            _ = await WriteAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = name, ["color"] = "#A0402A", ["transparency"] = 10, ["dryRun"] = true });
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");
            JsonElement created = await WriteAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = name, ["color"] = "#A0402A", ["transparency"] = 10 });
            pending.Add(created);
            long material = created.GetProperty("data").GetProperty("data").GetProperty("materials")[0].GetProperty("element").GetProperty("id").GetInt64();
            (await CountMaterialsAsync(client)).Should().Be(start + 1);
            JsonElement info = await MaterialAsync(client, material);
            info.GetProperty("color").GetString().Should().Be("#A0402A");
            info.GetProperty("transparency").GetInt32().Should().Be(10);

            // 2. A second name is refused.
            CallToolResult duplicateName = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_materials", new() { ["operation"] = "create", ["name"] = name, ["idempotencyKey"] = Key("same") }), cancellationToken: Ct);
            duplicateName.IsError.Should().BeTrue("the name is already used by a material");

            // 3. Duplicate.
            JsonElement duplicated = await WriteAsync(client, "manage_materials", new() { ["operation"] = "duplicate", ["materialId"] = material, ["newName"] = name + " copy" });
            pending.Add(duplicated);
            (await CountMaterialsAsync(client)).Should().Be(start + 2);

            // 4. Modify the colour and the identity, then undo both.
            JsonElement modified = await WriteAsync(client, "manage_materials", new() { ["operation"] = "modify", ["materialId"] = material, ["color"] = "#112233", ["shininess"] = 60 });
            (await MaterialAsync(client, material)).GetProperty("color").GetString().Should().Be("#112233");
            await UndoAsync(client, modified);
            (await MaterialAsync(client, material)).GetProperty("color").GetString().Should().Be("#A0402A");

            JsonElement identity = await WriteAsync(client, "manage_materials", new()
            {
                ["operation"] = "set_identity",
                ["materialId"] = material,
                ["values"] = new[] { new Dictionary<string, object?> { ["parameter"] = "ALL_MODEL_DESCRIPTION", ["value"] = "Materials " + suffix } },
            });
            identity.GetProperty("data").GetProperty("data").GetProperty("changedCount").GetInt32().Should().Be(1);
            await UndoAsync(client, identity);

            // 5. Assign to layer 0 of a duplicated wall type, move the wall to it, and measure it.
            JsonElement typeCopy = await WriteAsync(client, "manage_types", new() { ["operation"] = "duplicate", ["typeId"] = wallType, ["newName"] = name + " type" });
            pending.Add(typeCopy);
            long copy = typeCopy.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();
            JsonElement layer = await WriteAsync(client, "assign_material", new() { ["ids"] = new[] { copy }, ["materialId"] = material, ["layerIndex"] = 0 });
            pending.Add(layer);
            layer.GetProperty("data").GetProperty("data").GetProperty("mode").GetString().Should().Be("layer");
            JsonElement moved = await WriteAsync(client, "manage_types", new() { ["operation"] = "replace", ["typeId"] = wallType, ["toTypeId"] = copy, ["ids"] = new[] { wall } });
            JsonElement takeoff = await ReadAsync(client, "material_takeoff", new() { ["ids"] = new[] { wall } });
            takeoff.GetProperty("data").GetProperty("items").EnumerateArray()
                .Should().Contain(row => row.GetProperty("name").GetString() == name && row.GetProperty("volumeM3").GetDouble() > 0);
            await UndoAsync(client, moved);
            JsonElement afterUndo = await ReadAsync(client, "material_takeoff", new() { ["ids"] = new[] { wall } });
            afterUndo.GetProperty("data").GetProperty("items").EnumerateArray()
                .Should().NotContain(row => row.GetProperty("name").GetString() == name);

            // 6. Paint face 0 of the wall, measure the paint, then undo it.
            JsonElement painted = await WriteAsync(client, "assign_material", new() { ["ids"] = new[] { wall }, ["materialId"] = material, ["faceIndex"] = 0 });
            painted.GetProperty("data").GetProperty("data").GetProperty("changed").GetArrayLength().Should().Be(1);
            JsonElement paintTakeoff = await ReadAsync(client, "material_takeoff", new() { ["ids"] = new[] { wall } });
            paintTakeoff.GetProperty("data").GetProperty("items").EnumerateArray()
                .Should().Contain(row => row.GetProperty("name").GetString() == name && row.GetProperty("paintedAreaM2").GetDouble() > 0);
            await UndoAsync(client, painted);
            JsonElement unpainted = await ReadAsync(client, "material_takeoff", new() { ["ids"] = new[] { wall } });
            unpainted.GetProperty("data").GetProperty("items").EnumerateArray()
                .Should().NotContain(row => row.GetProperty("name").GetString() == name);

            // 7. Take-off of all the walls, by category.
            JsonElement allWalls = await ReadAsync(client, "material_takeoff", new() { ["categories"] = new[] { "OST_Walls" } });
            allWalls.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThan(0);
            allWalls.GetProperty("data").GetProperty("byCategory").GetArrayLength().Should().BeGreaterThan(0);

            // 8. Delete a throw-away material: the dry run lists it, the real delete cannot be undone.
            JsonElement throwAway = await WriteAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = name + " delete" });
            long toDelete = throwAway.GetProperty("data").GetProperty("data").GetProperty("materials")[0].GetProperty("element").GetProperty("id").GetInt64();
            JsonElement deleted = await WriteAsync(client, "manage_materials", new() { ["operation"] = "delete", ["materialIds"] = new[] { toDelete }, ["confirm"] = true });
            deleted.GetProperty("data").GetProperty("data").GetProperty("deletedCount").GetInt32().Should().Be(1);
            deleted.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            (await CountMaterialsAsync(client)).Should().Be(start + 2);
        }
        finally
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(pending[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }

        (await CountMaterialsAsync(client)).Should().Be(start);
        (await CountTypesAsync(client)).Should().Be(typesStart);
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await CallAsync(client, "run_write_tool", Gateway(tool, arguments));
    }

    private static Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_tool", Gateway(tool, arguments));

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<int> CountMaterialsAsync(McpClient client)
    {
        JsonElement materials = await ReadAsync(client, "list_materials", new() { ["limit"] = 500 });
        return materials.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<JsonElement> MaterialAsync(McpClient client, long id)
    {
        JsonElement materials = await ReadAsync(client, "list_materials", new() { ["ids"] = new[] { id } });
        return materials.GetProperty("data").GetProperty("items")[0].Clone();
    }

    private static async Task<int> CountTypesAsync(McpClient client)
    {
        JsonElement types = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 500 });
        return types.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<bool> IsModifiedAsync(ClientSession dev)
    {
        JsonElement raw = await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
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
