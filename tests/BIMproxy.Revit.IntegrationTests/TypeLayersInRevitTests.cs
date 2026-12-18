// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for <c>manage_types</c> 'set_layers' on <c>BIMproxy-Test-Building.rvt</c>: the layers of a
/// duplicated wall type are read, edited (dry run, insert, core boundaries), refused when Revit finds them invalid or the
/// type has none, and undone back to the exact first layers.
/// </summary>
public sealed class TypeLayersInRevitTests
{
    private const long SourceWallType = 1740;

    [Fact]
    public async Task Wall_type_layers_are_edited_checked_by_revit_and_undone_exactly()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);

        long l01 = levels.GetProperty("data").GetProperty("items").EnumerateArray().First(l => l.GetProperty("name").GetString() == "B L01").GetProperty("element").GetProperty("id").GetInt64();
        var pending = new List<string>();

        try
        {
            // A duplicate of a basic wall type, used by one free-standing wall away from the building.
            JsonElement duplicated = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "duplicate", ["typeId"] = SourceWallType, ["newName"] = "BIMproxy Layers " + Guid.NewGuid().ToString("N")[..6] });
            pending.Add(UndoId(duplicated));
            long type = duplicated.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();
            JsonElement wall = await CallJsonAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 70.0, 0.0 }, new[] { 75.0, 0.0 } },
                ["baseLevelId"] = l01,
                ["height"] = 3.0,
                ["typeId"] = type,
                ["idempotencyKey"] = Key("layers-wall"),
            });
            pending.Add(UndoId(wall));

            JsonElement first = await LayersAsync(client, type);
            first.GetProperty("editable").GetBoolean().Should().BeTrue("the copied type should be editable: " + first.GetRawText());
            int count = first.GetProperty("layers").GetArrayLength();
            double thickness = first.GetProperty("thickness").GetDouble();
            int[] core = first.GetProperty("coreLayers").EnumerateArray().Select(i => i.GetInt32()).ToArray();
            core.Should().HaveCount(2);
            await SaveAsync(dev);

            // 1. A dry run returns the new layers and changes nothing.
            object insulation = new Dictionary<string, object?> { ["action"] = "insert", ["index"] = 0, ["thickness"] = 0.1, ["function"] = "insulation" };
            JsonElement dry = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "set_layers", ["typeId"] = type, ["layers"] = new[] { insulation }, ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("data").GetProperty("layers").GetProperty("layers").GetArrayLength().Should().Be(count + 1);
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");

            // 2. Insulation outside the core and a finish appended inside: the wall follows its type.
            object finish = new Dictionary<string, object?> { ["action"] = "insert", ["index"] = count + 1, ["thickness"] = 0.015, ["function"] = "finish2" };
            JsonElement edited = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "set_layers", ["typeId"] = type, ["layers"] = new[] { insulation, finish } });
            pending.Add(UndoId(edited));
            edited.GetProperty("data").GetProperty("data").GetProperty("changedInstances").GetInt32().Should().Be(1);
            JsonElement second = await LayersAsync(client, type);
            second.GetProperty("layers").GetArrayLength().Should().Be(count + 2);
            second.GetProperty("layers")[0].GetProperty("function").GetString().Should().Be("insulation");
            second.GetProperty("thickness").GetDouble().Should().BeApproximately(thickness + 0.115, 1e-4);
            second.GetProperty("coreLayers").EnumerateArray().Select(i => i.GetInt32()).Should().Equal(core[0] + 1, core[1] + 1);

            // 3. The core boundaries move to take every layer.
            JsonElement moved = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "set_layers", ["typeId"] = type, ["coreLayers"] = new[] { 0, count + 1 } });
            pending.Add(UndoId(moved));
            (await LayersAsync(client, type)).GetProperty("coreLayers").EnumerateArray().Select(i => i.GetInt32()).Should().Equal(0, count + 1);

            // 4. A thick membrane is refused by Revit's own check, an index out of range before Revit: the type is unchanged.
            string unchanged = (await LayersAsync(client, type)).GetRawText();
            CallToolResult membrane = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new()
            {
                ["operation"] = "set_layers",
                ["typeId"] = type,
                ["layers"] = new[] { new Dictionary<string, object?> { ["action"] = "set", ["index"] = 0, ["function"] = "membrane" } },
                ["idempotencyKey"] = Key("membrane"),
            }), cancellationToken: Ct);
            membrane.IsError.Should().BeTrue();
            Text(membrane).Should().Contain("Revit refused");
            CallToolResult outOfRange = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new()
            {
                ["operation"] = "set_layers",
                ["typeId"] = type,
                ["layers"] = new[] { new Dictionary<string, object?> { ["action"] = "remove", ["index"] = 99 } },
                ["idempotencyKey"] = Key("range"),
            }), cancellationToken: Ct);
            outOfRange.IsError.Should().BeTrue();
            Text(outOfRange).Should().Contain("out of range");
            (await LayersAsync(client, type)).GetRawText().Should().Be(unchanged);

            // 5. A wall type without layers (curtain wall) is refused.
            JsonElement walls = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["includeLayers"] = true, ["limit"] = 500 });
            JsonElement? bare = walls.GetProperty("data").GetProperty("items").EnumerateArray().Cast<JsonElement?>().FirstOrDefault(t => !t!.Value.TryGetProperty("layers", out _));
            if (bare is { } curtain)
            {
                CallToolResult refused = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new()
                {
                    ["operation"] = "set_layers",
                    ["typeId"] = curtain.GetProperty("element").GetProperty("id").GetInt64(),
                    ["coreLayers"] = new[] { 0, 0 },
                    ["idempotencyKey"] = Key("bare"),
                }), cancellationToken: Ct);
                refused.IsError.Should().BeTrue();
            }

            // 6. Undo restores the exact first layers.
            await UndoAsync(client, moved);
            await UndoAsync(client, edited);
            pending.RemoveRange(pending.Count - 2, 2);
            (await LayersAsync(client, type)).GetRawText().Should().Be(first.GetRawText());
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

    private static async Task<JsonElement> LayersAsync(McpClient client, long typeId)
    {
        JsonElement types = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["includeLayers"] = true, ["limit"] = 500 });
        return types.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(t => t.GetProperty("element").GetProperty("id").GetInt64() == typeId)
            .GetProperty("layers");
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<bool> IsModifiedAsync(ClientSession dev)
    {
        JsonElement raw = await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
    }
}
