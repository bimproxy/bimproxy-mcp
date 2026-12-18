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
/// Revit 2027 integration tests for toolset <c>export</c> on <c>BIMproxy-Test-Building.rvt</c>, with a temporary allowed
/// folder set through the Debug dev method <c>bimproxy/dev/files</c> (restored after): a PDF of sheet A-101, a second export
/// refused without confirm, a DWG of the plan B L01, an image, a schedule CSV, the room CSV and the IFC of the model. The files
/// must exist and be non-empty, the model must stay unmodified and no staging folder may be left. NWC is exported when the
/// exporter is installed and refused with a reason otherwise.
/// </summary>
public sealed class ExportsInRevitTests
{
    private const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";

    [Fact]
    public async Task Exports_write_files_to_the_allowed_folder_refuse_overwrite_and_leave_the_model_untouched()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement views = await CallAsync(client, "list_views", new() { ["limit"] = 500 });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == "B L01");
        JsonElement sheets = await CallAsync(client, "list_sheets", new());
        JsonElement sheet = sheets.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(s => s.GetProperty("number").GetString() == "A-101");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object && sheet.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan B L01 and sheet A-101).");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        long sheetId = sheet.GetProperty("element").GetProperty("id").GetInt64();
        JsonElement schedule = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("viewType").GetString() == "Schedule");

        string root = Path.Combine(TestInstance.OutputFolder, "bimproxy-export-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(root);
        JsonElement previous = await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct);
        string previousFolders = previous.GetProperty("folders").GetRawText();
        await SaveAsync(dev);

        try
        {
            // Nothing allowed: refused with the way out. A read-only folder is refused too.
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[]}"), Ct);
            CallToolResult none = await ExportRawAsync(client, new() { ["format"] = "pdf", ["folder"] = "export", ["sheetIds"] = new[] { sheetId } });
            none.IsError.Should().BeTrue();
            Text(none).Should().Contain("folder_not_allowed");

            string folders = "{\"folders\":[{\"alias\":\"export\",\"path\":" + JsonSerializer.Serialize(root) + ",\"write\":true},{\"alias\":\"exportro\",\"path\":" + JsonSerializer.Serialize(Path.Combine(root, "ro")) + ",\"write\":false}]}";
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json(folders), Ct);
            CallToolResult readOnly = await ExportRawAsync(client, new() { ["format"] = "pdf", ["folder"] = "exportro", ["sheetIds"] = new[] { sheetId } });
            readOnly.IsError.Should().BeTrue();
            Text(readOnly).Should().Contain("folder_not_allowed");

            // The settings: allowed folders by alias, formats, IFC versions and the NWC exporter.
            JsonElement settings = await CallAsync(client, "run_tool", Gateway("list_export_settings", new()));
            JsonElement settingsData = settings.GetProperty("data");
            settingsData.GetProperty("formats").GetArrayLength().Should().Be(15);
            settingsData.GetProperty("folders").EnumerateArray().Any(f => f.GetProperty("alias").GetString() == "export" && f.GetProperty("write").GetBoolean()).Should().BeTrue();
            settingsData.GetProperty("ifcVersions").GetArrayLength().Should().BeGreaterThan(0);
            settings.GetRawText().Should().NotContain(root.Replace("\\", "\\\\", StringComparison.Ordinal), "full paths never leave BIMproxy");
            bool nwcAvailable = settingsData.GetProperty("nwcAvailable").GetBoolean();

            // PDF of the sheet: written, then refused without confirm (nothing changes), then replaced with confirm.
            JsonElement pdf = await ExportAsync(client, new() { ["format"] = "pdf", ["folder"] = "export", ["sheetIds"] = new[] { sheetId }, ["fileName"] = "sheet-a101", ["combine"] = true });
            pdf.GetProperty("data").GetProperty("files").GetArrayLength().Should().Be(1);
            string pdfPath = Path.Combine(root, "sheet-a101.pdf");
            File.Exists(pdfPath).Should().BeTrue();
            new FileInfo(pdfPath).Length.Should().BeGreaterThan(0);
            DateTime written = File.GetLastWriteTimeUtc(pdfPath);

            CallToolResult again = await ExportRawAsync(client, new() { ["format"] = "pdf", ["folder"] = "export", ["sheetIds"] = new[] { sheetId }, ["fileName"] = "sheet-a101", ["combine"] = true });
            again.IsError.Should().BeTrue();
            Text(again).Should().Contain("confirmation_required");
            File.GetLastWriteTimeUtc(pdfPath).Should().Be(written);

            JsonElement replaced = await ExportAsync(client, new() { ["format"] = "pdf", ["folder"] = "export", ["sheetIds"] = new[] { sheetId }, ["fileName"] = "sheet-a101", ["combine"] = true, ["confirm"] = true });
            replaced.GetProperty("data").GetProperty("overwrote").GetBoolean().Should().BeTrue();
            Directory.GetFiles(root, ".bimproxy-aside-*", SearchOption.AllDirectories).Should().BeEmpty("the replaced file's temporary copy is removed");

            // A numeric IFC version that is no named version is refused (Enum.TryParse alone would accept it).
            CallToolResult badIfc = await ExportRawAsync(client, new() { ["format"] = "ifc", ["folder"] = "export", ["fileName"] = "badversion", ["ifcVersion"] = "9999" });
            badIfc.IsError.Should().BeTrue();
            File.Exists(Path.Combine(root, "badversion.ifc")).Should().BeFalse();

            // DWG of the plan in a subfolder, and an image of it.
            _ = await ExportAsync(client, new() { ["format"] = "dwg", ["folder"] = "export", ["subfolder"] = "cad", ["viewIds"] = new[] { planId }, ["fileName"] = "plan" });
            NonEmptyFiles(Path.Combine(root, "cad"), "*.dwg").Should().NotBeEmpty();
            _ = await ExportAsync(client, new() { ["format"] = "image", ["folder"] = "export", ["subfolder"] = "img", ["viewIds"] = new[] { planId }, ["imageResolutionDpi"] = 72 });
            NonEmptyFiles(Path.Combine(root, "img"), "*.png").Should().NotBeEmpty();

            // A view that cannot take the format is reported, never a silent success.
            CallToolResult badFbx = await ExportRawAsync(client, new() { ["format"] = "fbx", ["folder"] = "export", ["viewIds"] = new[] { planId } });
            badFbx.IsError.Should().BeTrue();
            Text(badFbx).Should().Contain("3D");

            // Schedule CSV (when the model has a schedule) and the room data written by BIMproxy.
            if (schedule.ValueKind == JsonValueKind.Object)
            {
                long scheduleId = schedule.GetProperty("element").GetProperty("id").GetInt64();
                _ = await ExportAsync(client, new() { ["format"] = "schedule_csv", ["folder"] = "export", ["subfolder"] = "csv", ["viewIds"] = new[] { scheduleId } });
                NonEmptyFiles(Path.Combine(root, "csv"), "*.csv").Should().NotBeEmpty();
            }

            _ = await ExportAsync(client, new() { ["format"] = "room_data_csv", ["folder"] = "export", ["subfolder"] = "csv", ["fileName"] = "rooms" });
            string rooms = File.ReadAllText(Path.Combine(root, "csv", "rooms.csv"), Encoding.UTF8);
            rooms.Should().StartWith("Number,Name,Level,Area (m2),Volume (m3),Department");
            rooms.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length.Should().BeGreaterThan(1);

            // Shared parameters of the model: a shared parameter file in the allowed folder, the path aliased in the response,
            // the user's own shared parameter file setting left as it was. A model without shared parameters is refused with a reason.
            CallToolResult sharedParameters = await ExportRawAsync(client, new() { ["format"] = "shared-parameters", ["folder"] = "export", ["subfolder"] = "shared", ["fileName"] = "model-shared" });
            if (sharedParameters.IsError == true)
            {
                Text(sharedParameters).Should().Contain("no shared parameter");
            }
            else
            {
                Text(sharedParameters).Should().NotContain(root.Replace("\\", "\\\\", StringComparison.Ordinal), "full paths never leave BIMproxy");
                string sharedFile = File.ReadAllText(Path.Combine(root, "shared", "model-shared.txt"), Encoding.UTF8);
                sharedFile.Should().Contain("*GROUP").And.Contain("*PARAM").And.Contain("PARAM\t");
            }

            CallToolResult sharedWithViews = await ExportRawAsync(client, new() { ["format"] = "shared-parameters", ["folder"] = "export", ["viewIds"] = new[] { planId } });
            sharedWithViews.IsError.Should().BeTrue("shared-parameters takes no views");

            // IFC of the model: a transaction that is rolled back, so the document stays unmodified.
            _ = await ExportAsync(client, new() { ["format"] = "ifc", ["folder"] = "export", ["fileName"] = "model" });
            NonEmptyFiles(root, "model.ifc").Should().ContainSingle();

            // IFC with options: base quantities, common property sets, space boundaries; a mapping file below the folder.
            _ = await ExportAsync(client, new() { ["format"] = "ifc", ["folder"] = "export", ["fileName"] = "model-options", ["ifcBaseQuantities"] = true, ["ifcPropertySets"] = new[] { "common" }, ["ifcSpaceBoundaries"] = 1 });
            NonEmptyFiles(root, "model-options.ifc").Should().ContainSingle();
            CallToolResult noMapping = await ExportRawAsync(client, new() { ["format"] = "ifc", ["folder"] = "export", ["fileName"] = "model-map", ["ifcMappingFile"] = "missing.txt" });
            noMapping.IsError.Should().BeTrue();
            File.Exists(Path.Combine(root, "model-map.ifc")).Should().BeFalse();

            // SAT: 3D views only.
            CallToolResult badSat = await ExportRawAsync(client, new() { ["format"] = "sat", ["folder"] = "export", ["viewIds"] = new[] { planId } });
            badSat.IsError.Should().BeTrue();
            Text(badSat).Should().Contain("3D");
            JsonElement view3d = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("viewType").GetString() == "ThreeD");
            if (view3d.ValueKind == JsonValueKind.Object)
            {
                _ = await ExportAsync(client, new() { ["format"] = "sat", ["folder"] = "export", ["subfolder"] = "sat", ["viewIds"] = new[] { view3d.GetProperty("element").GetProperty("id").GetInt64() } });
                NonEmptyFiles(Path.Combine(root, "sat"), "*.sat").Should().NotBeEmpty();
            }
            (await IsModifiedAsync(dev)).Should().BeFalse("exports leave the model untouched");

            // NWC: exported when the exporter is installed, refused with a reason when it is not.
            CallToolResult nwc = await ExportRawAsync(client, new() { ["format"] = "nwc", ["folder"] = "export", ["fileName"] = "model" });
            if (nwcAvailable)
            {
                nwc.IsError.Should().NotBe(true, Text(nwc));
                NonEmptyFiles(root, "model.nwc").Should().ContainSingle();
            }
            else
            {
                nwc.IsError.Should().BeTrue();
                Text(nwc).Should().Contain("Navisworks");
            }

            Directory.GetDirectories(root, ".bimproxy-export-*", SearchOption.AllDirectories).Should().BeEmpty("the staging folder is always removed");
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Export_setups_are_created_changed_renamed_and_used_by_an_export()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement views = await CallAsync(client, "list_views", new() { ["limit"] = 500 });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan B L01).");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        string name = "BIMproxy test " + Guid.NewGuid().ToString("N")[..6];
        string renamed = name + " final";
        string root = Path.Combine(TestInstance.OutputFolder, "bimproxy-setup-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(root);
        JsonElement previous = await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct);
        string previousFolders = previous.GetProperty("folders").GetRawText();

        try
        {
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[{\"alias\":\"export\",\"path\":" + JsonSerializer.Serialize(root) + ",\"write\":true}]}"), Ct);

            CallToolResult dry = await RawAsync(client, "manage_export_setups", new() { ["operation"] = "create", ["kind"] = "dwg", ["name"] = name, ["hideScopeBoxes"] = true, ["dryRun"] = true });
            dry.IsError.Should().NotBe(true, Text(dry));

            CallToolResult created = await RawAsync(client, "manage_export_setups", new() { ["operation"] = "create", ["kind"] = "dwg", ["name"] = name, ["hideScopeBoxes"] = true, ["colors"] = "index", ["idempotencyKey"] = "setup-" + Guid.NewGuid().ToString("N"), ["confirm"] = true });
            created.IsError.Should().NotBe(true, Text(created));

            CallToolResult duplicate = await RawAsync(client, "manage_export_setups", new() { ["operation"] = "create", ["kind"] = "dwg", ["name"] = name, ["idempotencyKey"] = "setup-" + Guid.NewGuid().ToString("N") });
            duplicate.IsError.Should().BeTrue();
            Text(duplicate).Should().Contain("already exists");

            CallToolResult modified = await RawAsync(client, "manage_export_setups", new() { ["operation"] = "modify", ["kind"] = "dwg", ["name"] = name, ["newName"] = renamed, ["unit"] = "meter", ["sharedCoordinates"] = true, ["exportViewsAsExternalReferences"] = false, ["idempotencyKey"] = "setup-" + Guid.NewGuid().ToString("N"), ["confirm"] = true });
            modified.IsError.Should().NotBe(true, Text(modified));

            JsonElement settings = await CallAsync(client, "run_tool", Gateway("list_export_settings", new()));
            settings.GetProperty("data").GetProperty("dwgDxfSetups").EnumerateArray().Select(e => e.GetString()).Should().Contain(renamed).And.NotContain(name);

            _ = await ExportAsync(client, new() { ["format"] = "dwg", ["folder"] = "export", ["viewIds"] = new[] { planId }, ["setupName"] = renamed, ["fileName"] = "with-setup" });
            NonEmptyFiles(root, "*.dwg").Should().NotBeEmpty();

            CallToolResult missing = await RawAsync(client, "manage_export_setups", new() { ["operation"] = "modify", ["kind"] = "dgn", ["name"] = name, ["hideScopeBoxes"] = true, ["idempotencyKey"] = "setup-" + Guid.NewGuid().ToString("N") });
            missing.IsError.Should().BeTrue();
            Text(missing).Should().Contain("does not exist");
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static ValueTask<CallToolResult> RawAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<string> NonEmptyFiles(string folder, string pattern) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories).Where(f => new FileInfo(f).Length > 0).ToList()
            : [];

    private static Task<CallToolResult> ExportRawAsync(McpClient client, Dictionary<string, object?> arguments) =>
        client.CallToolRoutedAsync("run_write_tool", Gateway("export", arguments), cancellationToken: Ct).AsTask();

    private static Task<JsonElement> ExportAsync(McpClient client, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_write_tool", Gateway("export", arguments));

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
}
