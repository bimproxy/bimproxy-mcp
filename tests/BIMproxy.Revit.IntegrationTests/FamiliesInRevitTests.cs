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
/// Revit 2027 integration tests for toolset <c>families</c> on <c>BIMproxy-Test-Building.rvt</c>: duplicate, rename and replace a
/// wall type with each step undone, delete a used type (confirmation, then the instance goes with it), purge unused
/// (dry run, then a real purge limited to one duplicated type), and load a family from an allowed folder.
/// </summary>
public sealed class FamiliesInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";

    [Fact]
    public async Task Duplicate_rename_replace_delete_and_purge_types_are_undone_or_confirmed()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallAsync(client, "list_levels", new());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);

        long l01 = levels.GetProperty("data").GetProperty("items").EnumerateArray().First(l => l.GetProperty("name").GetString() == "B L01").GetProperty("element").GetProperty("id").GetInt64();
        string suffix = Guid.NewGuid().ToString("N")[..6];
        var pending = new List<string>();

        try
        {
            // A free-standing wall away from the building.
            JsonElement createdWall = await CallAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 60.0, 0.0 }, new[] { 66.0, 0.0 } },
                ["baseLevelId"] = l01,
                ["height"] = 3.0,
                ["typeId"] = 1740,
                ["idempotencyKey"] = Key("wall"),
            });
            pending.Add(UndoId(createdWall));
            long wall = createdWall.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
            int typesBefore = await CountTypesAsync(client, "OST_Walls");
            await SaveAsync(dev);

            // 1. The optional tools are reached through the gateways.
            JsonElement described = await CallAsync(client, "describe_tool", new() { ["tool"] = "manage_types" });
            described.GetProperty("data").GetProperty("callWith").GetString().Should().Be("run_write_tool");

            // 2. Duplicate (a dry run changes nothing), rename, replace on the free wall; everything is undone in reverse order.
            string dupName = "BIMproxy Families Dup " + suffix;
            _ = await ManageAsync(client, new() { ["operation"] = "duplicate", ["typeId"] = 1740, ["newName"] = dupName, ["dryRun"] = true });
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");
            JsonElement duplicated = await ManageAsync(client, new() { ["operation"] = "duplicate", ["typeId"] = 1740, ["newName"] = dupName });
            long dup = duplicated.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();
            (await CountTypesAsync(client, "OST_Walls")).Should().Be(typesBefore + 1);

            CallToolResult sameName = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new() { ["operation"] = "duplicate", ["typeId"] = 1740, ["newName"] = dupName, ["idempotencyKey"] = Key("same") }), cancellationToken: Ct);
            sameName.IsError.Should().BeTrue("the name is already used by a type of the family");

            // The family name depends on the language of the model: read it from the source type.
            JsonElement allWallTypes = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 500 });
            string familyName = allWallTypes.GetProperty("data").GetProperty("items").EnumerateArray()
                .First(t => t.GetProperty("element").GetProperty("id").GetInt64() == 1740)
                .GetProperty("familyName").GetString()!;
            JsonElement ofFamily = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["familyName"] = familyName, ["limit"] = 100 });
            ofFamily.GetProperty("data").GetProperty("items").EnumerateArray().Select(t => t.GetProperty("element").GetProperty("id").GetInt64()).Should().Contain(dup);

            string renamedName = dupName + " Renamed";
            JsonElement renamed = await ManageAsync(client, new() { ["operation"] = "rename", ["typeId"] = dup, ["newName"] = renamedName });
            (await TypeNameAsync(client, dup)).Should().Be(renamedName);

            JsonElement replaced = await ManageAsync(client, new() { ["operation"] = "replace", ["typeId"] = 1740, ["toTypeId"] = dup, ["ids"] = new[] { wall } });
            replaced.GetProperty("data").GetProperty("data").GetProperty("changedInstances").GetInt32().Should().Be(1);
            (await TypeIdAsync(client, wall)).Should().Be(dup);

            await UndoAsync(client, replaced);
            (await TypeIdAsync(client, wall)).Should().Be(1740);
            await UndoAsync(client, renamed);
            (await TypeNameAsync(client, dup)).Should().Be(dupName);
            await UndoAsync(client, duplicated);
            (await CountTypesAsync(client, "OST_Walls")).Should().Be(typesBefore);

            // 3. Delete of a used type: refused without confirm, then the type and its instance go.
            JsonElement second = await ManageAsync(client, new() { ["operation"] = "duplicate", ["typeId"] = 1740, ["newName"] = "BIMproxy Families Used " + suffix });
            long used = second.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();
            _ = await ManageAsync(client, new() { ["operation"] = "replace", ["typeId"] = 1740, ["toTypeId"] = used, ["ids"] = new[] { wall } });
            CallToolResult unconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new() { ["operation"] = "delete", ["typeIds"] = new[] { used }, ["idempotencyKey"] = Key("delete") }), cancellationToken: Ct);
            unconfirmed.IsError.Should().BeTrue();
            Text(unconfirmed).Should().Contain("confirmation_required");
            Text(unconfirmed).Should().MatchRegex("\"deleteCount\"\\s*:\\s*\"([2-9]|\\d{2,})\"", "the confirmation counts the type and its instance, not the type alone");
            JsonElement deleted = await ManageAsync(client, new() { ["operation"] = "delete", ["typeIds"] = new[] { used }, ["confirm"] = true });
            deleted.GetProperty("data").GetProperty("data").GetProperty("deletedInstances").GetInt32().Should().BeGreaterThanOrEqualTo(1);
            deleted.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            pending.Clear();
            (await CountTypesAsync(client, "OST_Walls")).Should().Be(typesBefore);

            // 4. Purge unused: the dry run lists, the real purge removes only the listed unused duplicate.
            await SaveAsync(dev);
            JsonElement overview = await WriteAsync(client, "purge_unused", new() { ["dryRun"] = true });
            overview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            overview.GetProperty("data").GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(0);
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");

            JsonElement third = await ManageAsync(client, new() { ["operation"] = "duplicate", ["typeId"] = 1740, ["newName"] = "BIMproxy Families Unused " + suffix });
            long unused = third.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();
            JsonElement preview = await WriteAsync(client, "purge_unused", new() { ["ids"] = new[] { unused }, ["dryRun"] = true });
            preview.GetProperty("data").GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(1);
            CallToolResult noConfirm = await client.CallToolRoutedAsync("run_write_tool", Gateway("purge_unused", new() { ["ids"] = new[] { unused }, ["idempotencyKey"] = Key("purge") }), cancellationToken: Ct);
            noConfirm.IsError.Should().BeTrue();
            Text(noConfirm).Should().Contain("confirmation_required");
            JsonElement purged = await WriteAsync(client, "purge_unused", new() { ["ids"] = new[] { unused }, ["confirm"] = true });
            purged.GetProperty("data").GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(1);
            (await CountTypesAsync(client, "OST_Walls")).Should().Be(typesBefore);
        }
        finally
        {
            pending.Reverse();
            foreach (string callId in pending)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Load_family_from_an_allowed_folder_is_refused_outside_it_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string libraries = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", "RVT 2027", "Libraries");
        Assert.SkipUnless(Directory.Exists(libraries) && Directory.EnumerateFiles(libraries, "*.rfa", SearchOption.AllDirectories).Any(), "No family library under " + libraries + ".");

        JsonElement previous = await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct);
        string previousFolders = previous.GetProperty("folders").GetRawText();
        await SaveAsync(dev);
        string? loadedCallId = null;

        try
        {
            // Nothing allowed: refused with the way out.
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[]}"), Ct);
            CallToolResult none = await client.CallToolRoutedAsync("run_tool", new Dictionary<string, object?> { ["tool"] = "list_family_files", ["arguments"] = new Dictionary<string, object?> { ["folder"] = "families" } }, cancellationToken: Ct);
            none.IsError.Should().BeTrue();
            Text(none).Should().Contain("folder_not_allowed");

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[{\"alias\":\"families\",\"path\":" + JsonSerializer.Serialize(libraries) + ",\"write\":false}]}"), Ct);
            JsonElement files = await CallAsync(client, "run_tool", new() { ["tool"] = "list_family_files", ["arguments"] = new Dictionary<string, object?> { ["folder"] = "families", ["limit"] = 500 } });
            JsonElement items = files.GetProperty("data").GetProperty("items");
            items.GetArrayLength().Should().BeGreaterThan(0);
            files.GetRawText().Should().NotContain(libraries.Replace("\\", "\\\\", StringComparison.Ordinal), "full paths never leave BIMproxy");

            // The smallest files of the library are precast or annotation oddities: prefer a plain furniture family.
            string? furniture = Directory.EnumerateDirectories(libraries, "*", SearchOption.AllDirectories)
                .Select(d => Path.GetRelativePath(libraries, d).Replace('\\', '/'))
                .Where(d => d.Count(c => c == '/') <= 1)
                .FirstOrDefault(d => d.EndsWith("/Mobilier", StringComparison.OrdinalIgnoreCase) || d.EndsWith("/Furniture", StringComparison.OrdinalIgnoreCase));
            JsonElement pool = furniture is null
                ? items
                : (await CallAsync(client, "run_tool", new() { ["tool"] = "list_family_files", ["arguments"] = new Dictionary<string, object?> { ["folder"] = "families", ["subfolder"] = furniture, ["limit"] = 500 } })).GetProperty("data").GetProperty("items");
            JsonElement chosen = pool.EnumerateArray().Where(f => !f.GetProperty("loaded").GetBoolean()).OrderBy(f => f.GetProperty("sizeBytes").GetInt64()).First();
            string path = chosen.GetProperty("path").GetString()!;

            // Escapes and unknown aliases are refused.
            CallToolResult escape = await client.CallToolRoutedAsync("run_write_tool", Gateway("load_family", new() { ["folder"] = "families", ["path"] = "../escape.rfa", ["idempotencyKey"] = Key("escape") }), cancellationToken: Ct);
            escape.IsError.Should().BeTrue();
            Text(escape).Should().Contain("folder_not_allowed");
            CallToolResult unknown = await client.CallToolRoutedAsync("run_write_tool", Gateway("load_family", new() { ["folder"] = "nope", ["path"] = path, ["idempotencyKey"] = Key("unknown") }), cancellationToken: Ct);
            Text(unknown).Should().Contain("folder_not_allowed");

            // Dry run, real load (new types), then undo removes the family.
            int familiesBefore = await CountFamiliesAsync(client);
            JsonElement dry = await WriteAsync(client, "load_family", new() { ["folder"] = "families", ["path"] = path, ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            JsonElement loaded = await WriteAsync(client, "load_family", new() { ["folder"] = "families", ["path"] = path });
            loadedCallId = UndoId(loaded);
            loaded.GetProperty("data").GetProperty("data").GetProperty("types").GetArrayLength().Should().BeGreaterThan(0);
            (await CountFamiliesAsync(client)).Should().BeGreaterThan(familiesBefore);

            // A second load of the same name is refused unless overwrite is asked for.
            CallToolResult again = await client.CallToolRoutedAsync("run_write_tool", Gateway("load_family", new() { ["folder"] = "families", ["path"] = path, ["idempotencyKey"] = Key("again") }), cancellationToken: Ct);
            again.IsError.Should().BeTrue();

            await UndoAsync(client, loaded);
            loadedCallId = null;
            (await CountFamiliesAsync(client)).Should().Be(familiesBefore);
        }
        finally
        {
            if (loadedCallId is not null)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = loadedCallId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "families-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static Task<JsonElement> ManageAsync(McpClient client, Dictionary<string, object?> arguments) => WriteAsync(client, "manage_types", arguments);

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await CallAsync(client, "run_write_tool", Gateway(tool, arguments));
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<long> TypeIdAsync(McpClient client, long id)
    {
        JsonElement result = await CallAsync(client, "get_element", new() { ["ids"] = new[] { id } });
        return result.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
    }

    private static async Task<string> TypeNameAsync(McpClient client, long typeId)
    {
        JsonElement types = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 500 });
        return types.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(t => t.GetProperty("element").GetProperty("id").GetInt64() == typeId)
            .GetProperty("name").GetString()!;
    }

    private static async Task<int> CountTypesAsync(McpClient client, string category)
    {
        JsonElement types = await CallAsync(client, "list_types", new() { ["category"] = category, ["limit"] = 500 });
        return types.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<int> CountFamiliesAsync(McpClient client)
    {
        JsonElement families = await CallAsync(client, "list_families", new() { ["limit"] = 500 });
        return families.GetProperty("data").GetProperty("totalCount").GetInt32();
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
