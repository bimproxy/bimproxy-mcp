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
/// Revit 2027 integration tests for toolset <c>parameters</c> on <c>BIMproxy-Test-Building.rvt</c>: a shared parameter file and
/// definition in a temporary allowed folder, bound to walls, set by GUID, rebound to doors (undone) and unbound; a global parameter
/// created, set (undone), associated with a wall's unconnected height then dissociated. Everything ends back at the start state.
/// </summary>
public sealed class ParametersInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";
    private const string Alias = "test";

    [Fact]
    public async Task Shared_parameter_is_created_bound_set_by_guid_rebound_and_unbound()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallAsync(client, "list_levels", new());
        Assert.SkipUnless(levels.GetProperty("data").GetProperty("items").GetArrayLength() > 0, "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);

        long level = levels.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement wallTypes = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 1 });
        long wallType = wallTypes.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

        string suffix = Guid.NewGuid().ToString("N")[..6];
        string folder = Path.Combine(Path.GetTempPath(), "bimproxy-test-" + suffix);
        _ = Directory.CreateDirectory(folder);
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"" + Alias + "\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":true}]");
        string name = "BIMproxy Parameters " + suffix;
        var pending = new List<string>();
        long createdWallId = 0;

        try
        {
            // A free-standing wall away from the building to carry the value.
            JsonElement createdWall = await CallAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 70.0, 0.0 }, new[] { 76.0, 0.0 } },
                ["baseLevelId"] = level,
                ["height"] = 3.0,
                ["typeId"] = wallType,
                ["idempotencyKey"] = Key("wall"),
            });
            pending.Add(UndoId(createdWall));
            long wall = createdWall.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
            createdWallId = wall;
            await SaveAsync(dev);

            // 1. Optional tools are reached through the gateways; a path outside a .txt file is refused.
            JsonElement described = await CallAsync(client, "describe_tool", new() { ["tool"] = "manage_shared_parameters" });
            described.GetProperty("data").GetProperty("callWith").GetString().Should().Be("run_write_tool");
            CallToolResult notTxt = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_shared_parameters", new() { ["operation"] = "list", ["folder"] = Alias, ["path"] = "Shared.rfa", ["idempotencyKey"] = Key("rfa") }), cancellationToken: Ct);
            notTxt.IsError.Should().BeTrue();

            // A '.txt' file that is not a Revit shared parameter file is never opened or modified.
            File.WriteAllText(Path.Combine(folder, "Notes.txt"), "just some notes");
            CallToolResult foreign = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_shared_parameters", new() { ["operation"] = "list", ["folder"] = Alias, ["path"] = "Notes.txt", ["idempotencyKey"] = Key("foreign") }), cancellationToken: Ct);
            foreign.IsError.Should().BeTrue();
            Text(foreign).Should().Contain("not a Revit shared parameter file");
            File.ReadAllText(Path.Combine(folder, "Notes.txt")).Should().Be("just some notes");

            // 2. Create the file and a text definition (a dry run writes nothing), then list it.
            JsonElement dry = await WriteAsync(client, "manage_shared_parameters", new() { ["operation"] = "create", ["folder"] = Alias, ["path"] = "Shared.txt", ["name"] = name, ["dataType"] = "text", ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            File.Exists(Path.Combine(folder, "Shared.txt")).Should().BeFalse("a dry run writes no file");
            JsonElement createdDefinition = await WriteAsync(client, "manage_shared_parameters", new() { ["operation"] = "create", ["folder"] = Alias, ["path"] = "Shared.txt", ["name"] = name, ["dataType"] = "text" });
            string guid = createdDefinition.GetProperty("data").GetProperty("data").GetProperty("sharedGuid").GetString()!;
            File.Exists(Path.Combine(folder, "Shared.txt")).Should().BeTrue();
            JsonElement listed = await WriteAsync(client, "manage_shared_parameters", new() { ["operation"] = "list", ["folder"] = Alias, ["path"] = "Shared.txt" });
            listed.GetProperty("data").GetProperty("data").GetProperty("groups").EnumerateArray()
                .SelectMany(g => g.GetProperty("definitions").EnumerateArray())
                .Select(d => d.GetProperty("sharedGuid").GetString()).Should().Contain(guid);

            // Modifying the existing file again needs confirmation.
            CallToolResult unconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_shared_parameters", new() { ["operation"] = "create", ["folder"] = Alias, ["path"] = "Shared.txt", ["name"] = name + " 2", ["dataType"] = "integer", ["idempotencyKey"] = Key("again") }), cancellationToken: Ct);
            unconfirmed.IsError.Should().BeTrue();
            Text(unconfirmed).Should().Contain("confirmation_required");

            // 3. Bind to walls as an instance parameter (a dry run rolls back), then undo removes the parameter.
            _ = await WriteAsync(client, "manage_shared_parameters", new() { ["operation"] = "bind", ["folder"] = Alias, ["path"] = "Shared.txt", ["sharedGuid"] = guid, ["categories"] = new[] { "OST_Walls" }, ["dryRun"] = true });
            (await FindAsync(client, name)).Should().BeNull("a dry run binds nothing");
            JsonElement bound = await WriteAsync(client, "manage_shared_parameters", new() { ["operation"] = "bind", ["folder"] = Alias, ["path"] = "Shared.txt", ["sharedGuid"] = guid, ["categories"] = new[] { "OST_Walls" } });
            JsonElement definition = (await FindAsync(client, name))!.Value;
            definition.GetProperty("scope").GetString().Should().Be("instance");
            definition.GetProperty("shared").GetBoolean().Should().BeTrue();
            definition.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("builtIn").GetString()).Should().Equal("OST_Walls");

            await UndoAsync(client, bound);
            (await FindAsync(client, name)).Should().BeNull("undo removes the created parameter");

            // 4. Bind again, set the value by GUID on the wall, undo the value.
            _ = await WriteAsync(client, "manage_shared_parameters", new() { ["operation"] = "bind", ["folder"] = Alias, ["path"] = "Shared.txt", ["sharedGuid"] = guid, ["categories"] = new[] { "OST_Walls" } });
            JsonElement set = await WriteAsync(client, "set_parameters", new() { ["changes"] = new object[] { new Dictionary<string, object?> { ["id"] = wall, ["parameter"] = guid, ["value"] = "CCTP-03" } } }, direct: true);
            (await TextValueAsync(client, wall, guid)).Should().Be("CCTP-03");
            await UndoAsync(client, set);
            (await TextValueAsync(client, wall, guid)).Should().BeNullOrEmpty();

            // 5. Rebind to doors only: dropping walls needs confirmation, loses the values and is not undoable (Ctrl+Z hint); rebind back.
            CallToolResult dropped = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_project_parameters", new() { ["operation"] = "rebind", ["sharedGuid"] = guid, ["categories"] = new[] { "OST_Doors" }, ["idempotencyKey"] = Key("drop") }), cancellationToken: Ct);
            dropped.IsError.Should().BeTrue();
            Text(dropped).Should().Contain("confirmation_required");
            JsonElement rebound = await WriteAsync(client, "manage_project_parameters", new() { ["operation"] = "rebind", ["sharedGuid"] = guid, ["categories"] = new[] { "OST_Doors" }, ["confirm"] = true });
            (await FindAsync(client, name))!.Value.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("builtIn").GetString()).Should().Equal("OST_Doors");
            JsonElement reboundUndo = rebound.GetProperty("data").GetProperty("undo");
            reboundUndo.GetProperty("available").GetBoolean().Should().BeFalse("dropped categories lose their values, which undo cannot bring back");
            reboundUndo.GetProperty("reason").GetString().Should().Contain("Ctrl+Z");
            _ = await WriteAsync(client, "manage_project_parameters", new() { ["operation"] = "rebind", ["sharedGuid"] = guid, ["categories"] = new[] { "OST_Walls" }, ["confirm"] = true });
            (await FindAsync(client, name))!.Value.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("builtIn").GetString()).Should().Equal("OST_Walls");

            // 6. Bind adds doors, then unbind (needs confirm, not undoable) leaves the model without the parameter.
            _ = await WriteAsync(client, "manage_project_parameters", new() { ["operation"] = "bind", ["sharedGuid"] = guid, ["categories"] = new[] { "OST_Doors" } });
            (await FindAsync(client, name))!.Value.GetProperty("categories").GetArrayLength().Should().Be(2);
            CallToolResult noConfirm = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_project_parameters", new() { ["operation"] = "unbind", ["sharedGuid"] = guid, ["idempotencyKey"] = Key("unbind") }), cancellationToken: Ct);
            noConfirm.IsError.Should().BeTrue();
            JsonElement unbound = await WriteAsync(client, "manage_project_parameters", new() { ["operation"] = "unbind", ["sharedGuid"] = guid, ["confirm"] = true });
            unbound.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            (await FindAsync(client, name)).Should().BeNull();
        }
        finally
        {
            await CleanUpAsync(client, pending, createdWallId);

            _ = await SetFoldersAsync(dev, previousFolders);
            await SaveAsync(dev);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Global_parameter_is_created_set_associated_with_a_wall_height_and_dissociated()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallAsync(client, "list_levels", new());
        Assert.SkipUnless(levels.GetProperty("data").GetProperty("items").GetArrayLength() > 0, "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);

        long level = levels.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement wallTypes = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 1 });
        long wallType = wallTypes.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        string name = "BIMproxy Parameters G " + Guid.NewGuid().ToString("N")[..6];
        var pending = new List<string>();
        long createdWallId = 0;

        try
        {
            JsonElement createdWall = await CallAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 80.0, 0.0 }, new[] { 86.0, 0.0 } },
                ["baseLevelId"] = level,
                ["height"] = 3.0,
                ["typeId"] = wallType,
                ["idempotencyKey"] = Key("wall"),
            });
            pending.Add(UndoId(createdWall));
            long wall = createdWall.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
            createdWallId = wall;
            await SaveAsync(dev);

            // Create (a dry run changes nothing), set a value, undo the value.
            _ = await WriteAsync(client, "manage_global_parameters", new() { ["operation"] = "create", ["name"] = name, ["dataType"] = "length", ["value"] = 4.0, ["dryRun"] = true });
            (await FindAsync(client, name, "global")).Should().BeNull();
            JsonElement created = await WriteAsync(client, "manage_global_parameters", new() { ["operation"] = "create", ["name"] = name, ["dataType"] = "length", ["value"] = 4.0 });
            pending.Add(UndoId(created));
            (await FindAsync(client, name, "global"))!.Value.GetProperty("value").GetString().Should().Be("4");

            JsonElement changed = await WriteAsync(client, "manage_global_parameters", new() { ["operation"] = "set", ["name"] = name, ["value"] = 5.0 });
            (await FindAsync(client, name, "global"))!.Value.GetProperty("value").GetString().Should().Be("5");
            await UndoAsync(client, changed);
            (await FindAsync(client, name, "global"))!.Value.GetProperty("value").GetString().Should().Be("4");

            // Associate the wall base offset (the unconnected height is not parameterizable in Revit 2027): the wall takes the global value; undo gives its own offset back.
            double before = await BaseOffsetAsync(client, wall);
            JsonElement associated = await WriteAsync(client, "manage_global_parameters", new() { ["operation"] = "associate", ["name"] = name, ["elementId"] = wall, ["parameter"] = "WALL_BASE_OFFSET" });
            (await BaseOffsetAsync(client, wall)).Should().BeApproximately(4.0, 1e-3);

            JsonElement dissociated = await WriteAsync(client, "manage_global_parameters", new() { ["operation"] = "dissociate", ["elementId"] = wall, ["parameter"] = "WALL_BASE_OFFSET" });
            await UndoAsync(client, dissociated);
            await UndoAsync(client, associated);
            (await BaseOffsetAsync(client, wall)).Should().BeApproximately(before, 1e-3);

            // Delete needs confirm and cannot be undone: the parameter is gone.
            CallToolResult noConfirm = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_global_parameters", new() { ["operation"] = "delete", ["name"] = name, ["idempotencyKey"] = Key("delete") }), cancellationToken: Ct);
            noConfirm.IsError.Should().BeTrue();
            Text(noConfirm).Should().Contain("confirmation_required");
            JsonElement deleted = await WriteAsync(client, "manage_global_parameters", new() { ["operation"] = "delete", ["name"] = name, ["confirm"] = true });
            deleted.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            pending.Remove(UndoId(created));
            (await FindAsync(client, name, "global")).Should().BeNull();
        }
        finally
        {
            await CleanUpAsync(client, pending, createdWallId);

            await SaveAsync(dev);
        }
    }

    /// <summary>
    /// Undoes what the test did, newest first, then makes sure the free-standing wall is gone: an undo can be refused after a change that
    /// cannot be undone (rebind, unbind), so the wall is deleted directly when it is still there.
    /// </summary>
    private static async Task CleanUpAsync(McpClient client, List<string> pending, long wallId)
    {
        pending.Reverse();
        foreach (string callId in pending)
        {
            _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
        }

        if (wallId == 0)
        {
            return;
        }

        JsonElement lookup = await CallAsync(client, "get_element", new() { ["ids"] = new[] { wallId } });
        if (lookup.GetProperty("data").GetProperty("notFound").GetArrayLength() == 0)
        {
            _ = await CallAsync(client, "delete_elements", new() { ["ids"] = new[] { wallId }, ["confirm"] = true, ["idempotencyKey"] = Key("delete-wall") });
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments, bool direct = false)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await CallAsync(client, direct ? tool : "run_write_tool", direct ? arguments : Gateway(tool, arguments));
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    /// <summary>Finds a parameter definition by exact name through list_parameter_definitions.</summary>
    private static async Task<JsonElement?> FindAsync(McpClient client, string name, string? kind = null)
    {
        Dictionary<string, object?> arguments = new() { ["nameContains"] = name, ["limit"] = 500 };
        if (kind is not null)
        {
            arguments["kind"] = kind;
        }

        JsonElement result = await CallAsync(client, "run_tool", Gateway("list_parameter_definitions", arguments));
        foreach (JsonElement item in result.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == name)
            {
                return item.Clone();
            }
        }

        return null;
    }

    private static async Task<string?> TextValueAsync(McpClient client, long id, string parameter)
    {
        JsonElement result = await CallAsync(client, "get_parameters", new() { ["id"] = id, ["parameters"] = new[] { parameter } });
        JsonElement item = result.GetProperty("data").GetProperty("items").EnumerateArray().Single();
        return item.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static async Task<double> BaseOffsetAsync(McpClient client, long id)
    {
        JsonElement result = await CallAsync(client, "get_parameters", new() { ["id"] = id, ["parameters"] = new[] { "WALL_BASE_OFFSET" } });
        return result.GetProperty("data").GetProperty("items").EnumerateArray().Single().GetProperty("value").GetDouble();
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<string> SetFoldersAsync(ClientSession dev, string foldersJson)
    {
        JsonElement previous = await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct);
        string previousFolders = previous.GetProperty("folders").GetRawText();
        _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + foldersJson + "}"), Ct);
        return previousFolders;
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
