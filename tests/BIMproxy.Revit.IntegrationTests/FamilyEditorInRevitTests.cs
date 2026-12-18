// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
/// Revit 2027 integration tests of the family editor on a copy of <c>BIMproxy-Test-Family.rfa</c> next to the Building model:
/// parameters, types, reference planes, a labelled dimension, a form and an association, each undoable step undone once;
/// save as an .rfa in an allowed folder; load selected types from a type catalog; load the open family document into the
/// project; edit the loaded family and reload it over itself.
/// </summary>
public sealed class FamilyEditorInRevitTests
{
    [Fact]
    public async Task A_family_is_edited_saved_loaded_by_catalog_types_and_reloaded_after_an_edit_in_the_project()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement info = await CallJsonAsync(client, "get_document_info", new());
        Assert.SkipUnless((await IdsAsync(client, "OST_Walls", 2)).Count >= 2, "Requires BIMproxy-Test-Building.rvt.");
        string projectId = info.GetProperty("document").GetProperty("documentId").GetString()!;
        HostStatusResult status = (await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct)).Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        string original = status.Documents.Single(d => d.IsActive).PathName;
        string source = Path.Combine(Path.GetDirectoryName(original)!, "BIMproxy-Test-Family.rfa");
        Assert.SkipUnless(File.Exists(source), "Requires tests/models/BIMproxy-Test-Family.rfa.");

        string temp = Path.Combine(TestInstance.OutputFolder, "bimproxy-family-editor-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(temp);
        CopyShared(source, Path.Combine(temp, "family-copy.rfa"));
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"famedit\",\"path\":" + JsonSerializer.Serialize(temp) + ",\"write\":true}]");
        string familyDoc;
        long? loadedFamily = null;
        await SaveAsync(dev);

        try
        {
            JsonElement opened = await WriteJsonAsync(client, "open_document", new() { ["folder"] = "famedit", ["path"] = "family-copy.rfa" });
            familyDoc = opened.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;

            // A family operation on the project is refused with the way out.
            CallToolResult onProject = await client.CallToolRoutedAsync("run_write_tool", Gateway("edit_family", new() { ["operation"] = "list", ["documentId"] = projectId, ["idempotencyKey"] = Key("project") }), cancellationToken: Ct);
            ErrorCode(Text(onProject)).Should().Be("invalid_arguments");

            JsonElement listed = await EditAsync(client, familyDoc, new() { ["operation"] = "list" });
            listed.GetProperty("parameters").ValueKind.Should().Be(JsonValueKind.Array);

            // Types and parameters: a dry run changes nothing, an undo removes the parameter again.
            _ = await EditAsync(client, familyDoc, new() { ["operation"] = "add_type", ["typeName"] = "BIMproxy Type A" });
            JsonElement dry = await EditAsync(client, familyDoc, new() { ["operation"] = "add_parameter", ["name"] = "BIMproxy Width", ["dryRun"] = true });
            dry.GetProperty("parameters").GetArrayLength().Should().Be(0);
            JsonElement width = await EditWriteAsync(client, familyDoc, new() { ["operation"] = "add_parameter", ["name"] = "BIMproxy Width", ["value"] = 0.6 });
            width.GetProperty("data").GetProperty("data").GetProperty("parameters")[0].GetProperty("value").GetString().Should().Be("0.6");
            await UndoAsync(client, familyDoc, width);
            (await ParameterNamesAsync(client, familyDoc)).Should().NotContain("BIMproxy Width");

            _ = await EditAsync(client, familyDoc, new() { ["operation"] = "add_parameter", ["name"] = "BIMproxy Width", ["value"] = 0.6 });
            _ = await EditAsync(client, familyDoc, new() { ["operation"] = "add_parameter", ["name"] = "BIMproxy Depth", ["formula"] = "BIMproxy Width / 2" });
            JsonElement typed = await EditWriteAsync(client, familyDoc, new() { ["operation"] = "set_parameter", ["name"] = "BIMproxy Width", ["typeName"] = "BIMproxy Type A", ["value"] = 0.9 });
            await UndoAsync(client, familyDoc, typed);

            // Two reference planes, a dimension between them labelled by the width (undone once), an extrusion whose end follows the depth.
            long left = ElementId(await EditAsync(client, familyDoc, new() { ["operation"] = "add_reference_plane", ["path"] = new[] { new[] { -0.3, -1.0 }, new[] { -0.3, 1.0 } }, ["name"] = "BIMproxy Left" }));
            long right = ElementId(await EditAsync(client, familyDoc, new() { ["operation"] = "add_reference_plane", ["path"] = new[] { new[] { 0.3, -1.0 }, new[] { 0.3, 1.0 } }, ["name"] = "BIMproxy Right" }));
            JsonElement labelled = await EditWriteAsync(client, familyDoc, new() { ["operation"] = "add_dimension", ["referenceIds"] = new[] { left, right }, ["name"] = "BIMproxy Width" });
            labelled.GetProperty("data").GetProperty("data").GetProperty("parameters")[0].GetProperty("name").GetString().Should().Be("BIMproxy Width");
            await UndoAsync(client, familyDoc, labelled);
            _ = await EditAsync(client, familyDoc, new() { ["operation"] = "add_dimension", ["referenceIds"] = new[] { left, right }, ["name"] = "BIMproxy Width" });

            double[][] square = [[-0.3, -0.2], [0.3, -0.2], [0.3, 0.2], [-0.3, 0.2]];
            JsonElement form = await EditWriteAsync(client, familyDoc, new() { ["operation"] = "add_form", ["form"] = "extrusion", ["outline"] = square, ["end"] = 0.4 });
            await UndoAsync(client, familyDoc, form);
            long extrusion = ElementId((await EditWriteAsync(client, familyDoc, new() { ["operation"] = "add_form", ["form"] = "extrusion", ["outline"] = square, ["end"] = 0.4 })).GetProperty("data").GetProperty("data"));
            _ = await EditAsync(client, familyDoc, new() { ["operation"] = "associate", ["elementId"] = extrusion, ["parameter"] = "EXTRUSION_END_PARAM", ["name"] = "BIMproxy Depth" });
            (await EditAsync(client, familyDoc, new() { ["operation"] = "list" })).GetProperty("forms").EnumerateArray()
                .Select(f => f.GetProperty("element").GetProperty("id").GetInt64()).Should().Contain(extrusion);

            // The face of the extrusion on the right plane is locked; the undo removes the lock, which is made again.
            JsonElement locked = await EditWriteAsync(client, familyDoc, new() { ["operation"] = "add_alignment", ["elementId"] = extrusion, ["referenceIds"] = new[] { right } });
            await UndoAsync(client, familyDoc, locked);
            _ = await EditAsync(client, familyDoc, new() { ["operation"] = "add_alignment", ["elementId"] = extrusion, ["referenceIds"] = new[] { right } });

            // Removals are undone: the depth comes back with its formula and its association, the width with its value and
            // the formula of the depth that Revit dropped with it, the type with its values.
            JsonElement removedDepth = await EditWriteAsync(client, familyDoc, new() { ["operation"] = "remove_parameter", ["name"] = "BIMproxy Depth", ["confirm"] = true });
            await UndoAsync(client, familyDoc, removedDepth);
            JsonElement depth = await ParameterAsync(client, familyDoc, "BIMproxy Depth");
            depth.GetProperty("formula").GetString().Should().Be("BIMproxy Width / 2");
            depth.GetProperty("associated").GetInt32().Should().Be(1);

            // The width also labels the dimension: the undo labels it again or says so.
            JsonElement removedWidth = await EditWriteAsync(client, familyDoc, new() { ["operation"] = "remove_parameter", ["name"] = "BIMproxy Width", ["confirm"] = true });
            JsonElement widthBack = await CallJsonAsync(client, "undo_action", new() { ["documentId"] = familyDoc, ["callId"] = UndoId(removedWidth), ["idempotencyKey"] = Key("undo") });
            widthBack.GetRawText().Should().NotContain("Not restored");
            (await ParameterAsync(client, familyDoc, "BIMproxy Width")).GetProperty("value").GetString().Should().Be("0.6");
            (await ParameterAsync(client, familyDoc, "BIMproxy Depth")).GetProperty("formula").GetString().Should().Be("BIMproxy Width / 2");

            // The last type of a family cannot be deleted: a second one is added first.
            _ = await EditAsync(client, familyDoc, new() { ["operation"] = "add_type", ["typeName"] = "BIMproxy Type B" });
            JsonElement deletedType = await EditWriteAsync(client, familyDoc, new() { ["operation"] = "delete_type", ["typeName"] = "BIMproxy Type A" });
            await UndoAsync(client, familyDoc, deletedType);
            (await EditAsync(client, familyDoc, new() { ["operation"] = "list" })).GetProperty("types").EnumerateArray().Select(t => t.GetString()).Should().Contain("BIMproxy Type A");

            // Saved as an .rfa of the allowed folder.
            JsonElement saved = await WriteJsonAsync(client, "save_document", new() { ["documentId"] = familyDoc, ["mode"] = "save_as", ["folder"] = "famedit", ["fileName"] = "BIMproxy-Edited", ["confirm"] = true });
            File.Exists(Path.Combine(temp, "BIMproxy-Edited.rfa")).Should().BeTrue();
            familyDoc = saved.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;

            // Only the catalog types asked for are loaded; the undo removes the family.
            await File.WriteAllTextAsync(Path.Combine(temp, "BIMproxy-Edited.txt"), ",BIMproxy Width##LENGTH##MILLIMETERS\r\nCat A,700\r\nCat B,800\r\n", Encoding.UTF8, Ct);
            JsonElement catalogDry = await WriteJsonAsync(client, "load_family", new() { ["documentId"] = projectId, ["folder"] = "famedit", ["path"] = "BIMproxy-Edited.rfa", ["types"] = new[] { "Cat A" }, ["dryRun"] = true });
            catalogDry.GetProperty("data").GetProperty("data").GetProperty("availableTypes").EnumerateArray().Select(t => t.GetString()).Should().Equal("Cat A", "Cat B");
            JsonElement catalog = await WriteJsonAsync(client, "load_family", new() { ["documentId"] = projectId, ["folder"] = "famedit", ["path"] = "BIMproxy-Edited.rfa", ["types"] = new[] { "Cat A" } });
            catalog.GetProperty("data").GetProperty("data").GetProperty("types").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().Equal("Cat A");
            // Undoing a load deletes the family with its internal elements, which can pass the confirmation threshold.
            _ = await CallJsonAsync(client, "undo_action", new() { ["documentId"] = projectId, ["callId"] = UndoId(catalog), ["confirm"] = true, ["idempotencyKey"] = Key("catalog-undo") });

            // The open family document goes into the project, then it is closed.
            JsonElement loaded = await WriteJsonAsync(client, "load_family", new() { ["documentId"] = projectId, ["familyDocumentId"] = familyDoc });
            loadedFamily = loaded.GetProperty("data").GetProperty("data").GetProperty("family").GetProperty("id").GetInt64();
            _ = await WriteJsonAsync(client, "close_document", new() { ["documentId"] = familyDoc });

            // Edited from the project and reloaded over itself; the edit copy keeps the file path, so it is closed apart, its changes discarded.
            JsonElement edit = await WriteJsonAsync(client, "edit_family", new() { ["documentId"] = projectId, ["operation"] = "open", ["familyId"] = loadedFamily });
            string editDoc = edit.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;
            _ = await EditAsync(client, editDoc, new() { ["operation"] = "add_parameter", ["name"] = "BIMproxy Note", ["dataType"] = "text", ["value"] = "reloaded" });
            CallToolResult unconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("load_family", new() { ["documentId"] = projectId, ["familyDocumentId"] = editDoc, ["overwrite"] = true, ["idempotencyKey"] = Key("reload") }), cancellationToken: Ct);
            ErrorCode(Text(unconfirmed)).Should().Be("confirmation_required");
            JsonElement reloaded = await WriteJsonAsync(client, "load_family", new() { ["documentId"] = projectId, ["familyDocumentId"] = editDoc, ["overwrite"] = true, ["confirm"] = true });
            reloaded.GetProperty("data").GetProperty("data").GetProperty("overwritten").GetBoolean().Should().BeTrue();
            _ = await WriteJsonAsync(client, "close_document", new() { ["documentId"] = editDoc, ["discardChanges"] = true, ["confirm"] = true });
        }
        finally
        {
            // Family documents left open by a failed step are closed without saving.
            foreach (string id in (await CallJsonAsync(client, "list_documents", new())).GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(d => d.GetProperty("documentId").GetString()!).Where(id => id != projectId).ToList())
            {
                _ = await client.CallToolRoutedAsync("run_write_tool", Gateway("close_document", new() { ["documentId"] = id, ["discardChanges"] = true, ["confirm"] = true, ["idempotencyKey"] = Key("close") }), cancellationToken: Ct);
            }

            if (loadedFamily is { } family)
            {
                _ = await client.CallToolRoutedAsync("run_write_tool", Gateway("purge_unused", new() { ["documentId"] = projectId, ["ids"] = new[] { family }, ["confirm"] = true, ["idempotencyKey"] = Key("purge") }), cancellationToken: Ct);
            }

            _ = await SetFoldersAsync(dev, previousFolders);
            await SaveAsync(dev);
            Directory.Delete(temp, recursive: true);
        }
    }

    private static async Task<JsonElement> EditWriteAsync(McpClient client, string documentId, Dictionary<string, object?> arguments)
    {
        arguments["documentId"] = documentId;
        return await WriteJsonAsync(client, "edit_family", arguments);
    }

    private static async Task<JsonElement> EditAsync(McpClient client, string documentId, Dictionary<string, object?> arguments) =>
        (await EditWriteAsync(client, documentId, arguments)).GetProperty("data").GetProperty("data");

    private static async Task UndoAsync(McpClient client, string documentId, JsonElement write) =>
        _ = await CallJsonAsync(client, "undo_action", new() { ["documentId"] = documentId, ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<List<string>> ParameterNamesAsync(McpClient client, string documentId) =>
        (await EditAsync(client, documentId, new() { ["operation"] = "list" })).GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("name").GetString()!).ToList();

    private static async Task<JsonElement> ParameterAsync(McpClient client, string documentId, string name) =>
        (await EditAsync(client, documentId, new() { ["operation"] = "list" })).GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);

    private static long ElementId(JsonElement data) => data.GetProperty("element").GetProperty("id").GetInt64();

    private static void CopyShared(string source, string target)
    {
        // Revit keeps its own handle on the open model: read it with the widest sharing.
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }
}
