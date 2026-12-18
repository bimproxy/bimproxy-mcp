// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Optional toolsets end to end on <c>BIMproxy-Test-Building.rvt</c>, through the MCP server like a real AI client.
/// A material assigned to a duplicate of a wall type, a free wall of that type with a new project parameter set on it, a 3D view
/// with a section box on a new sheet, the definition of a schedule, a clash search and the model statistics. Every write is one
/// undoable journal entry, no response holds a canary, and after the undos the model counts match the start.
/// </summary>
public sealed class ToolsetsAcceptanceInRevitTests
{
    private const string FolderAlias = "acceptance";

    [Fact]
    public async Task Material_parameter_view_sheet_schedule_clashes_and_statistics_in_undoable_calls_without_leaks()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "The toolsets acceptance requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");
        long l00 = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();
        long wallType = FirstTypeId(await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 1 }));
        List<long> existingWalls = await IdsAsync(client, "OST_Walls");
        await SaveAsync(dev);

        string suffix = Guid.NewGuid().ToString("N")[..6];
        string folder = Path.Combine(TestInstance.OutputFolder, "bimproxy-acceptance-" + suffix);
        _ = Directory.CreateDirectory(folder);
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"" + FolderAlias + "\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":true}]");

        var undoIds = new List<string>();

        try
        {
            await using CanaryScope canaries = new(client, dev);
            await canaries.SetupAsync(existingWalls[0]);

            // Starting state (canaries in place): counts of everything the scenario touches.
            Counts start = await CountsAsync(client);

            // 1. A material.
            JsonElement material = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = "BIMproxy Acc Mat " + suffix, ["color"] = "#A0402A" });
            undoIds.Add(UndoId(material));
            long materialId = material.GetProperty("data").GetProperty("data").GetProperty("materials")[0].GetProperty("element").GetProperty("id").GetInt64();

            // 2. A duplicate of the wall type, whose first layer gets the material.
            JsonElement duplicate = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "duplicate", ["typeId"] = wallType, ["newName"] = "BIMproxy Acc Type " + suffix });
            undoIds.Add(UndoId(duplicate));
            long duplicateType = duplicate.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();
            JsonElement assigned = await WriteJsonAsync(client, "assign_material", new() { ["ids"] = new[] { duplicateType }, ["materialId"] = materialId, ["layerIndex"] = 0 });
            undoIds.Add(UndoId(assigned));

            // 3. A free wall of that type, away from the building.
            JsonElement wallCall = await CallJsonAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 70.0, 0.0 }, new[] { 76.0, 0.0 } },
                ["baseLevelId"] = l00,
                ["height"] = 3.0,
                ["typeId"] = duplicateType,
                ["idempotencyKey"] = Key("wall"),
            });
            undoIds.Add(UndoId(wallCall));
            long wall = wallCall.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();

            // 4. A project parameter (shared definition in a temporary allowed folder, then bound to walls) set on that wall.
            JsonElement definition = await WriteJsonAsync(client, "manage_shared_parameters", new()
            {
                ["operation"] = "create",
                ["folder"] = FolderAlias,
                ["path"] = "Shared.txt",
                ["name"] = "BIMproxy Acc Param " + suffix,
                ["dataType"] = "text",
            });
            string guid = definition.GetProperty("data").GetProperty("data").GetProperty("sharedGuid").GetString()!;
            JsonElement bound = await WriteJsonAsync(client, "manage_shared_parameters", new()
            {
                ["operation"] = "bind",
                ["folder"] = FolderAlias,
                ["path"] = "Shared.txt",
                ["sharedGuid"] = guid,
                ["categories"] = new[] { "OST_Walls" },
            });
            undoIds.Add(UndoId(bound));
            JsonElement valueSet = await CallJsonAsync(client, "set_parameters", new()
            {
                ["changes"] = new object[] { new Dictionary<string, object?> { ["id"] = wall, ["parameter"] = guid, ["value"] = "CCTP-03" } },
                ["idempotencyKey"] = Key("param-value"),
            });
            undoIds.Add(UndoId(valueSet));

            // 5. A 3D view with a section box on a new sheet.
            JsonElement view = await CallJsonAsync(client, "create_view", new() { ["kind"] = "threeD", ["name"] = "BIMproxy Acc 3D " + suffix, ["idempotencyKey"] = Key("view") });
            undoIds.Add(UndoId(view));
            long viewId = view.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();
            JsonElement sectionBox = await WriteJsonAsync(client, "set_view_properties", new() { ["viewIds"] = new[] { viewId }, ["sectionBox"] = true });
            undoIds.Add(UndoId(sectionBox));
            JsonElement sheet = await WriteJsonAsync(client, "create_sheet", new() { ["number"] = "ACC-" + suffix[..4], ["name"] = "BIMproxy Acc Sheet " + suffix });
            undoIds.Add(UndoId(sheet));
            long sheetId = sheet.GetProperty("data").GetProperty("data").GetProperty("sheet").GetProperty("element").GetProperty("id").GetInt64();
            JsonElement placed = await WriteJsonAsync(client, "place_view_on_sheet", new() { ["sheetId"] = sheetId, ["viewId"] = viewId });
            undoIds.Add(UndoId(placed));

            // 6. The definition of an existing schedule (one is created for the read when the model has none).
            JsonElement[] schedules = (await CallJsonAsync(client, "list_views", new() { ["viewType"] = "Schedule" }))
                .GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            long scheduleId;
            if (schedules.Length > 0)
            {
                scheduleId = schedules[0].GetProperty("element").GetProperty("id").GetInt64();
            }
            else
            {
                JsonElement created = await WriteJsonAsync(client, "create_schedule", new() { ["category"] = "Doors", ["name"] = "BIMproxy Acc Schedule " + suffix, ["fields"] = new[] { "ALL_MODEL_MARK" } });
                undoIds.Add(UndoId(created));
                scheduleId = created.GetProperty("data").GetProperty("data").GetProperty("schedule").GetProperty("id").GetInt64();
            }

            JsonElement definitionRead = await ReadJsonAsync(client, "get_schedule_definition", new() { ["scheduleId"] = scheduleId });
            definitionRead.GetProperty("data").GetProperty("fields").GetArrayLength().Should().BeGreaterThan(0);

            // 7. Clashes and statistics.
            JsonElement clashes = await ReadJsonAsync(client, "find_clashes", new()
            {
                ["a"] = new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" } },
                ["b"] = new Dictionary<string, object?> { ["categories"] = new[] { "OST_Doors" } },
                ["limit"] = 50,
            });
            clashes.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(0);
            JsonElement statistics = await ReadJsonAsync(client, "model_statistics", new());
            statistics.GetProperty("data").ValueKind.Should().Be(JsonValueKind.Object);

            // 8. The changes are really there before the undos.
            Counts changed = await CountsAsync(client);
            changed.Walls.Should().Be(start.Walls + 1);
            changed.WallTypes.Should().Be(start.WallTypes + 1);
            changed.Materials.Should().Be(start.Materials + 1);
            changed.Sheets.Should().Be(start.Sheets + 1);
            changed.Views.Should().BeGreaterThan(start.Views);
            changed.Bindings.Should().Be(start.Bindings + 1);

            // 9. One journal entry per write call, each with the elements it touched.
            JsonElement journal = await dev.Connection.SendRequestAsync(RevealMethod, Json("{\"action\":\"recentJournal\"}"), Ct);
            JsonElement[] entries = journal.GetProperty("recentJournal").EnumerateArray()
                .Where(e => undoIds.Contains(e.GetProperty("callId").GetString()!)).ToArray();
            entries.Should().HaveCount(undoIds.Count, "each write call is one journal entry");
            entries.Should().OnlyContain(e => !e.GetProperty("argumentsJson").GetString()!.Contains("anary", StringComparison.OrdinalIgnoreCase));

            // 10. Undo, latest first; the model is back to its start.
            for (int i = undoIds.Count - 1; i >= 0; i--)
            {
                _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = undoIds[i], ["idempotencyKey"] = Key("undo-" + i) });
                undoIds.RemoveAt(i);
            }

            Counts end = await CountsAsync(client);
            end.Should().Be(start);
            (await IdsAsync(client, "OST_Walls")).Should().BeEquivalentTo(existingWalls);
        }
        finally
        {
            for (int i = undoIds.Count - 1; i >= 0; i--)
            {
                CallToolResult undo = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoIds[i], ["idempotencyKey"] = Key("cleanup-" + i) },
                    cancellationToken: Ct);
                undo.IsError.Should().NotBe(true, "cleanup undo: " + Text(undo));
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            Directory.Delete(folder, recursive: true);
            await SaveAsync(dev);
        }
    }

    private static long FirstTypeId(JsonElement response) =>
        response.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

    private static async Task<int> TotalAsync(McpClient client, string tool, Dictionary<string, object?> arguments, bool gateway)
    {
        JsonElement result = gateway ? await ReadJsonAsync(client, tool, arguments) : await CallJsonAsync(client, tool, arguments);
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<Counts> CountsAsync(McpClient client) => new(
        (await IdsAsync(client, "OST_Walls")).Count,
        await TotalAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 1 }, gateway: false),
        await TotalAsync(client, "list_materials", new() { ["limit"] = 1 }, gateway: true),
        await TotalAsync(client, "list_views", new() { ["limit"] = 1 }, gateway: false),
        await TotalAsync(client, "list_sheets", new() { ["limit"] = 1 }, gateway: false),
        await TotalAsync(client, "list_parameter_definitions", new() { ["limit"] = 1 }, gateway: true));

    /// <summary>Counts of what the scenario touches: walls, wall types, materials, views, sheets and parameter bindings.</summary>
    private sealed record Counts(int Walls, int WallTypes, int Materials, int Views, int Sheets, int Bindings);
}
