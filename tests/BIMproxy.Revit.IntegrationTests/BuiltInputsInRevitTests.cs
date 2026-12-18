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
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests whose inputs are built by the test (no sample file is shipped), on <c>BIMproxy-Test-Building.rvt</c>:
/// IFC, SAT and DGN files exported from the model then linked or imported, a copy of <c>BIMproxy-Test-Plateau.rvt</c> opened as a
/// second document to copy elements from, a detail line copied between two plans, and a legend and guide grid copied from a new
/// document made from Revit's default template. Generated files live in the test output folder and are deleted; every document the
/// tests open is closed without saving.
/// </summary>
public sealed class BuiltInputsInRevitTests
{
    private const string CloseDocumentMethod = IpcProtocol.DevMethodPrefix + "closeDocument";
    private const string ActiveDocumentMethod = IpcProtocol.DevMethodPrefix + "activeDocument";

    [Fact]
    public async Task An_ifc_exported_from_the_model_is_linked_listed_and_removed_and_a_sat_is_imported()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long planId = await PlanIdAsync(client, "B L01");
        string folder = NewFolder("gen");
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"generated\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":true}]");
        await SaveAsync(dev);
        var undo = new List<string>();
        var linkTypes = new List<long>();
        try
        {
            // 1. The model as IFC, linked: it is listed with the Revit links, then removed with its type.
            _ = await ExportAsync(client, new() { ["format"] = "ifc", ["folder"] = "generated", ["fileName"] = "model" });
            File.Exists(Path.Combine(folder, "model.ifc")).Should().BeTrue();
            new FileInfo(Path.Combine(folder, "model.ifc")).Length.Should().BeGreaterThan(0);

            JsonElement ifc = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "link_ifc", ["folder"] = "generated", ["path"] = "model.ifc", ["placement"] = "origin" });
            (long ifcType, long ifcInstance) = LinkIds(ifc);
            linkTypes.Add(ifcType);
            (await ListedAsync(client, "revit")).Should().Contain(i => i.Instance == ifcInstance && i.Type == ifcType);
            _ = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "remove", ["linkTypeId"] = ifcType, ["confirm"] = true });
            linkTypes.Remove(ifcType);
            (await ListedAsync(client, "revit")).Should().NotContain(i => i.Instance == ifcInstance);

            // 2. A 3D view of the model as SAT, imported into the plan.
            long view3d = await ThreeDViewAsync(client, undo);
            _ = await ExportAsync(client, new() { ["format"] = "sat", ["folder"] = "generated", ["viewIds"] = new[] { view3d }, ["fileName"] = "built-input-model" });
            Directory.EnumerateFiles(folder, "built-input-model*.sat").Where(f => new FileInfo(f).Length > 0).Should().NotBeEmpty();
            string sat = Path.GetFileName(Directory.EnumerateFiles(folder, "built-input-model*.sat").First());

            JsonElement imported = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "import_3d", ["folder"] = "generated", ["path"] = sat, ["viewId"] = planId, ["placement"] = "origin" });
            (long satType, long satInstance) = LinkIds(imported);
            if (satType > 0)
            {
                linkTypes.Add(satType);
            }

            (await ListedAsync(client, "cad")).Should().Contain(i => i.Instance == satInstance);
            _ = await WriteJsonAsync(client, "manage_links", satType > 0
                ? new() { ["operation"] = "remove", ["linkTypeId"] = satType, ["confirm"] = true }
                : new() { ["operation"] = "remove", ["instanceId"] = satInstance, ["confirm"] = true });
            linkTypes.Remove(satType);
            (await ListedAsync(client, "cad")).Should().NotContain(i => i.Instance == satInstance);

            // DGN: Revit refused to export the plan in the integration runs, so DGN link and import stay unverified.
            // SKP, 3DM and point clouds cannot be built: Revit has no exporter for them and ReCap makes the point clouds.
        }
        finally
        {
            foreach (long type in linkTypes)
            {
                _ = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "remove", ["linkTypeId"] = type, ["confirm"] = true, ["idempotencyKey"] = Key("cleanup-link") }), cancellationToken: Ct);
            }

            await UndoAllAsync(client, undo);
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Elements_are_copied_from_a_second_document_and_a_detail_between_two_plans_each_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string original = await ActivePathAsync(dev);
        string? plateau = FindModel(original, "BIMproxy-Test-Plateau.rvt");
        Assert.SkipUnless(plateau is not null, "Requires tests/models/BIMproxy-Test-Plateau.rvt.");
        Assert.SkipUnless(await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");

        JsonElement plans = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        long[] planIds = plans.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(v => !v.GetProperty("isTemplate").GetBoolean())
            .Select(v => v.GetProperty("element").GetProperty("id").GetInt64())
            .Take(2)
            .ToArray();
        Assert.SkipUnless(planIds.Length == 2, "Requires two plan views.");

        string folder = NewFolder("copy");
        string copy = Path.Combine(folder, "second-document.rvt");
        CopyShared(plateau!, copy);
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"second\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":false}]");
        await SaveAsync(dev);
        var undo = new List<string>();
        bool opened = false;
        long[] typesBefore = await TypeIdsAsync(client);

        try
        {
            // 1. The copy of the Plateau model is a second open document; its walls are the source.
            JsonElement open = await WriteJsonAsync(client, "open_document", new() { ["folder"] = "second", ["path"] = "second-document.rvt" });
            opened = true;
            string sourceId = open.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;
            JsonElement sourceWalls = await CallJsonAsync(client, "query_elements", new() { ["documentId"] = sourceId, ["categories"] = new[] { "OST_Walls" }, ["fields"] = Array.Empty<string>(), ["limit"] = 3 });
            long[] ids = sourceWalls.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            ids.Length.Should().BeGreaterThan(0);
            _ = await dev.Connection.SendRequestAsync(ActiveDocumentMethod, Json("{\"path\":" + JsonSerializer.Serialize(original) + "}"), Ct);
            (await ActivePathAsync(dev)).Should().Be(original);

            // 2. copy_from_document: needs confirmation, a dry run changes nothing; the copies land far from the building; undo removes them.
            int walls = await CountAsync(client, "OST_Walls");
            Dictionary<string, object?> arguments = new() { ["ids"] = ids, ["operation"] = "copy_from_document", ["sourceDocumentId"] = sourceId, ["vector"] = new[] { 300.0, 300.0 } };
            JsonElement dry = await WriteJsonAsync(client, "modify_elements", new(arguments) { ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await CountAsync(client, "OST_Walls")).Should().Be(walls);

            CallToolResult unconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("modify_elements", new(arguments) { ["idempotencyKey"] = Key("unconfirmed") }), cancellationToken: Ct);
            unconfirmed.IsError.Should().BeTrue();
            Text(unconfirmed).Should().Contain("confirmation_required");

            JsonElement copied = await WriteJsonAsync(client, "modify_elements", new(arguments) { ["confirm"] = true });
            undo.Add(UndoId(copied));
            copied.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().BeGreaterThanOrEqualTo(ids.Length);
            (await CountAsync(client, "OST_Walls")).Should().Be(walls + ids.Length);
            await UndoAsync(client, copied);
            undo.Clear();
            (await CountAsync(client, "OST_Walls")).Should().Be(walls);

            // 3. copy_to_view: a detail line of one plan pasted aligned into the other; undo removes the copies.
            JsonElement line = await WriteJsonAsync(client, "draw_detail", new()
            {
                ["viewId"] = planIds[0],
                ["kind"] = "line",
                ["points"] = new[] { new[] { 120.0, 120.0 }, new[] { 123.0, 120.0 }, new[] { 123.0, 123.0 } },
            });
            undo.Add(UndoId(line));
            long[] lines = line.GetProperty("data").GetProperty("data").GetProperty("created").EnumerateArray().Select(c => c.GetProperty("id").GetInt64()).ToArray();
            lines.Length.Should().Be(2);
            JsonElement pasted = await WriteJsonAsync(client, "modify_elements", new() { ["ids"] = lines, ["operation"] = "copy_to_view", ["targetViewId"] = planIds[1] });
            undo.Add(UndoId(pasted));
            long[] pastedIds = pasted.GetProperty("data").GetProperty("data").GetProperty("created").EnumerateArray().Select(c => c.GetProperty("id").GetInt64()).ToArray();
            pastedIds.Length.Should().Be(lines.Length);
            pastedIds.Should().NotIntersectWith(lines);
            await UndoAsync(client, pasted);
            undo.RemoveAt(undo.Count - 1);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await DeleteNewTypesAsync(client, typesBefore);
            if (opened)
            {
                _ = await dev.Connection.SendRequestAsync(CloseDocumentMethod, Json("{\"path\":" + JsonSerializer.Serialize(copy) + ",\"activatePath\":" + JsonSerializer.Serialize(original) + "}"), Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
            Directory.Delete(folder, recursive: true);
        }

        (await ActivePathAsync(dev)).Should().Be(original);
    }

    [Fact]
    public async Task A_legend_and_a_guide_grid_of_a_new_default_template_document_are_copied_into_the_model()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string original = await ActivePathAsync(dev);
        Assert.SkipUnless(await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");
        string folder = NewFolder("template");
        string source = Path.Combine(folder, "template-source.rvt");
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"template\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":true}]");
        await SaveAsync(dev);
        var undo = new List<string>();
        var skipped = new List<string>();
        bool opened = false;

        try
        {
            CallToolResult created = await client.CallToolRoutedAsync("run_write_tool", Gateway("new_document", new() { ["folder"] = "template", ["fileName"] = "template-source", ["idempotencyKey"] = Key("new") }), cancellationToken: Ct);
            Assert.SkipWhen(created.IsError == true, "Revit's default project template could not make a document: " + Text(created));
            opened = true;
            using JsonDocument createdJson = JsonDocument.Parse(Text(created));
            string sourceId = createdJson.RootElement.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;

            JsonElement legends = await CallJsonAsync(client, "list_views", new() { ["documentId"] = sourceId, ["viewType"] = "Legend" });
            long[] legendIds = legends.GetProperty("data").GetProperty("items").EnumerateArray()
                .Where(v => !v.GetProperty("isTemplate").GetBoolean())
                .Select(v => v.GetProperty("element").GetProperty("id").GetInt64())
                .ToArray();
            JsonElement gridResult = await CallJsonAsync(client, "query_elements", new() { ["documentId"] = sourceId, ["categories"] = new[] { "OST_GuideGrid" }, ["fields"] = Array.Empty<string>(), ["limit"] = 5 });
            long[] gridIds = gridResult.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            _ = await dev.Connection.SendRequestAsync(ActiveDocumentMethod, Json("{\"path\":" + JsonSerializer.Serialize(original) + "}"), Ct);
            (await ActivePathAsync(dev)).Should().Be(original);

            // A legend: copied with its content into the model, then duplicated and given a component.
            if (legendIds.Length == 0)
            {
                skipped.Add("The default template has no legend to copy.");
            }
            else
            {
                long[] legendsBefore = await ViewIdsAsync(client, "Legend");
                JsonElement copied = await WriteJsonAsync(client, "modify_elements", new() { ["ids"] = new[] { legendIds[0] }, ["operation"] = "copy_from_document", ["sourceDocumentId"] = sourceId, ["confirm"] = true });
                undo.Add(UndoId(copied));
                long legendId = (await ViewIdsAsync(client, "Legend")).Except(legendsBefore).Single();

                JsonElement duplicate = await WriteJsonAsync(client, "duplicate_view", new() { ["viewId"] = legendId, ["name"] = "BIMproxy built legend" });
                undo.Add(UndoId(duplicate));
                long duplicateId = duplicate.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();
                List<long> components = await IdsAsync(client, "OST_LegendComponents");
                if (components.Count == 0)
                {
                    skipped.Add("The copied legend holds no component, so place_legend_component has none to repeat.");
                }
                else
                {
                    JsonElement types = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Doors", ["limit"] = 1 });
                    long typeId = types.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
                    JsonElement placed = await WriteJsonAsync(client, "place_legend_component", new() { ["viewId"] = duplicateId, ["typeId"] = typeId, ["point"] = new[] { 0.1, 0.1 } });
                    undo.Add(UndoId(placed));
                    placed.GetProperty("data").GetProperty("data").GetProperty("component").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
                }
            }

            // A guide grid: copied, then assigned to a new sheet.
            if (gridIds.Length == 0)
            {
                skipped.Add("The default template has no guide grid to copy.");
            }
            else
            {
                int gridsBefore = (await IdsAsync(client, "OST_GuideGrid")).Count;
                JsonElement copied = await WriteJsonAsync(client, "modify_elements", new() { ["ids"] = new[] { gridIds[0] }, ["operation"] = "copy_from_document", ["sourceDocumentId"] = sourceId, ["confirm"] = true });
                undo.Add(UndoId(copied));
                (await IdsAsync(client, "OST_GuideGrid")).Count.Should().Be(gridsBefore + 1);
                long gridId = copied.GetProperty("data").GetProperty("data").GetProperty("created")[0].GetProperty("id").GetInt64();
                JsonElement sheet = await WriteJsonAsync(client, "create_sheet", new() { ["number"] = "A-9GH", ["name"] = "BIMproxy built guide grid" });
                undo.Add(UndoId(sheet));
                long sheetId = sheet.GetProperty("data").GetProperty("data").GetProperty("sheet").GetProperty("element").GetProperty("id").GetInt64();
                JsonElement assigned = await WriteJsonAsync(client, "manage_sheets", new() { ["operation"] = "assign_guide_grid", ["sheetIds"] = new[] { sheetId }, ["guideGridId"] = gridId });
                undo.Add(UndoId(assigned));
                assigned.GetProperty("data").GetProperty("data").GetProperty("changedCount").GetInt32().Should().Be(1);
            }
        }
        finally
        {
            await UndoAllAsync(client, undo);
            if (opened)
            {
                _ = await dev.Connection.SendRequestAsync(CloseDocumentMethod, Json("{\"path\":" + JsonSerializer.Serialize(source) + ",\"activatePath\":" + JsonSerializer.Serialize(original) + "}"), Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
            Directory.Delete(folder, recursive: true);
        }

        Assert.SkipWhen(skipped.Count > 0, string.Join(" ", skipped));
    }

    private static string NewFolder(string kind)
    {
        string folder = Path.Combine(TestInstance.OutputFolder, "bimproxy-" + kind + "-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(folder);
        return folder;
    }

    private static (long Type, long Instance) LinkIds(JsonElement write)
    {
        JsonElement data = write.GetProperty("data").GetProperty("data");
        long type = data.TryGetProperty("linkType", out JsonElement t) && t.ValueKind == JsonValueKind.Object ? t.GetProperty("id").GetInt64() : 0;
        return (type, data.GetProperty("instance").GetProperty("id").GetInt64());
    }

    private static async Task<List<(long Instance, long Type)>> ListedAsync(McpClient client, string kind)
    {
        JsonElement links = await CallJsonAsync(client, "list_links", new() { ["kind"] = kind, ["limit"] = 500 });
        return links.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("instance").GetProperty("id").GetInt64(),
                // CAD items carry no type.
                i.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.Object ? type.GetProperty("id").GetInt64() : 0L))
            .ToList();
    }

    private static async Task<long> PlanIdAsync(McpClient client, string name)
    {
        JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == name);
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan " + name + ").");
        return plan.GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<long[]> ViewIdsAsync(McpClient client, string viewType)
    {
        JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = viewType });
        return views.GetProperty("data").GetProperty("items").EnumerateArray().Select(v => v.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
    }

    private static async Task<long> ThreeDViewAsync(McpClient client, List<string> undo)
    {
        JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "ThreeD" });
        JsonElement existing = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => !v.GetProperty("isTemplate").GetBoolean());
        if (existing.ValueKind == JsonValueKind.Object)
        {
            return existing.GetProperty("element").GetProperty("id").GetInt64();
        }

        JsonElement created = await WriteJsonAsync(client, "create_view", new() { ["kind"] = "threeD", ["name"] = "BIMproxy built 3D " + Guid.NewGuid().ToString("N")[..6] });
        undo.Add(UndoId(created));
        return created.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallJsonAsync(client, "query_elements", new() { ["categories"] = new[] { category }, ["fields"] = Array.Empty<string>(), ["limit"] = 1 });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<long[]> TypeIdsAsync(McpClient client)
    {
        JsonElement types = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 500 });
        return types.GetProperty("data").GetProperty("items").EnumerateArray().Select(t => t.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
    }

    // The wall types a copy brings along stay after its undo: remove the ones the test added.
    private static async Task DeleteNewTypesAsync(McpClient client, long[] before)
    {
        long[] added = [.. (await TypeIdsAsync(client)).Except(before)];
        if (added.Length > 0)
        {
            _ = await client.CallToolRoutedAsync("delete_elements", new Dictionary<string, object?> { ["ids"] = added, ["confirm"] = true, ["idempotencyKey"] = Key("cleanup-types") }, cancellationToken: Ct);
        }
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task UndoAllAsync(McpClient client, List<string> callIds)
    {
        for (int i = callIds.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = callIds[i], ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
        }

        callIds.Clear();
    }

    private static async Task<string> ActivePathAsync(ClientSession dev)
    {
        JsonElement raw = await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).PathName;
    }

    private static string? FindModel(string activePath, string name)
    {
        string beside = Path.Combine(Path.GetDirectoryName(activePath) ?? string.Empty, name);
        if (File.Exists(beside))
        {
            return beside;
        }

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

    // export takes no idempotency key: it writes files only.
    private static async Task<JsonElement> ExportAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway("export", arguments), cancellationToken: Ct);
        result.IsError.Should().NotBe(true, "export: " + Text(result));
        using JsonDocument document = JsonDocument.Parse(Text(result));
        return document.RootElement.Clone();
    }
}
