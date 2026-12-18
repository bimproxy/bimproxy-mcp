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
/// Revit 2027 integration tests for the file kinds of <c>manage_links</c> beyond Revit and CAD, and for the named project locations of
/// <c>set_coordinates</c>, on <c>BIMproxy-Test-Building.rvt</c>. Images are placed from a generated PNG; IFC, point clouds and 3D files
/// are checked up to their dry run and their refusals (no such sample file is shipped). Everything created is removed.
/// </summary>
public sealed class FilesAndLocationsInRevitTests
{
    // A 1 x 1 PNG.
    private const string TinyPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    [Fact]
    public async Task An_image_is_placed_listed_and_removed_and_the_other_file_kinds_validate_their_arguments()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan B L01).");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();

        string folder = Path.Combine(TestInstance.OutputFolder, "bimproxy-test-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "photo.png"), Convert.FromBase64String(TinyPng));
        foreach (string name in new[] { "scan.rcp", "model.3dm", "site.dgn", "building.ifc" })
        {
            File.WriteAllText(Path.Combine(folder, name), "x");
        }

        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"fichiers\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":false}]");
        await SaveAsync(dev);
        int imagesBefore = await CountAsync(client, "image");
        long? imageType = null;

        try
        {
            // 1. Refusals say why: wrong extension, a page for a raster image, an IFC needs a writable folder.
            CallToolResult wrongKind = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "import_image", ["folder"] = "fichiers", ["path"] = "scan.rcp", ["idempotencyKey"] = Key("kind") }), cancellationToken: Ct);
            wrongKind.IsError.Should().BeTrue();
            Text(wrongKind).Should().Contain("invalid_arguments");

            CallToolResult page = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "import_image", ["folder"] = "fichiers", ["path"] = "photo.png", ["page"] = 2, ["idempotencyKey"] = Key("page") }), cancellationToken: Ct);
            page.IsError.Should().BeTrue();
            Text(page).Should().Contain("PDF");

            CallToolResult readOnly = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "link_ifc", ["folder"] = "fichiers", ["path"] = "building.ifc", ["idempotencyKey"] = Key("ifc") }), cancellationToken: Ct);
            readOnly.IsError.Should().BeTrue();
            Text(readOnly).Should().Contain("read-only");

            // 2. Dry runs of the kinds that need a real Revit file validate the arguments and change nothing.
            foreach ((string operation, string path) in new[] { ("link_point_cloud", "scan.rcp"), ("import_3d", "model.3dm"), ("import_cad", "site.dgn") })
            {
                JsonElement dry = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = operation, ["folder"] = "fichiers", ["path"] = path, ["dryRun"] = true });
                dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue(operation);
            }

            // 3. The image: a dry run changes nothing; the real one is listed as an image of the view, without the full path.
            JsonElement imageDry = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "import_image", ["folder"] = "fichiers", ["path"] = "photo.png", ["viewId"] = planId, ["dryRun"] = true });
            imageDry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await CountAsync(client, "image")).Should().Be(imagesBefore);

            JsonElement placed = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "import_image", ["folder"] = "fichiers", ["path"] = "photo.png", ["viewId"] = planId, ["position"] = new[] { 2.0, 3.0 } });
            JsonElement data = placed.GetProperty("data").GetProperty("data");
            imageType = data.GetProperty("linkType").GetProperty("id").GetInt64();
            long instance = data.GetProperty("instance").GetProperty("id").GetInt64();
            placed.GetRawText().Should().NotContain(folder.Replace("\\", "\\\\", StringComparison.Ordinal), "full paths never leave BIMproxy");
            (await CountAsync(client, "image")).Should().Be(imagesBefore + 1);

            JsonElement listed = await CallJsonAsync(client, "list_links", new() { ["kind"] = "image", ["limit"] = 500 });
            JsonElement item = listed.GetProperty("data").GetProperty("items").EnumerateArray().First(i => i.GetProperty("instance").GetProperty("id").GetInt64() == instance);
            item.GetProperty("type").GetProperty("id").GetInt64().Should().Be(imageType.Value);
            item.GetProperty("ownerView").GetProperty("id").GetInt64().Should().Be(planId);

            // 4. Removing the instance keeps the type; removing the type clears it.
            CallToolResult unconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "remove", ["instanceId"] = instance, ["idempotencyKey"] = Key("remove") }), cancellationToken: Ct);
            unconfirmed.IsError.Should().BeTrue();
            Text(unconfirmed).Should().Contain("confirmation_required");
            _ = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "remove", ["instanceId"] = instance, ["confirm"] = true });
            (await CountAsync(client, "image")).Should().Be(imagesBefore);
            _ = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "remove", ["linkTypeId"] = imageType, ["confirm"] = true });
            imageType = null;
        }
        finally
        {
            if (imageType is not null)
            {
                _ = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("manage_links", new() { ["operation"] = "remove", ["linkTypeId"] = imageType, ["confirm"] = true, ["idempotencyKey"] = Key("cleanup") }),
                    cancellationToken: Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_project_location_is_created_renamed_made_current_and_deleted()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement start = (await ReadJsonAsync(client, "get_coordinates", new())).GetProperty("data");
        long original = start.GetProperty("activeLocation").GetProperty("element").GetProperty("id").GetInt64();
        int locationsBefore = start.GetProperty("locations").GetArrayLength();
        await SaveAsync(dev);
        long? created = null;

        try
        {
            // 1. A copy of the current location, named; a dry run changes nothing; a duplicate name is refused.
            JsonElement dry = await WriteJsonAsync(client, "set_coordinates", new() { ["operation"] = "create_location", ["name"] = "BIMproxy test location", ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await LocationsAsync(client)).Should().HaveCount(locationsBefore);

            JsonElement create = await WriteJsonAsync(client, "set_coordinates", new() { ["operation"] = "create_location", ["name"] = "BIMproxy test location" });
            created = create.GetProperty("data").GetProperty("data").GetProperty("location").GetProperty("id").GetInt64();
            (await LocationsAsync(client)).Should().HaveCount(locationsBefore + 1);

            CallToolResult duplicate = await client.CallToolRoutedAsync("run_write_tool", Gateway("set_coordinates", new() { ["operation"] = "create_location", ["name"] = "BIMproxy test location", ["idempotencyKey"] = Key("duplicate") }), cancellationToken: Ct);
            duplicate.IsError.Should().BeTrue();
            Text(duplicate).Should().Contain("already has this name");

            // 2. Rename, then undo the rename.
            JsonElement renamed = await WriteJsonAsync(client, "set_coordinates", new() { ["operation"] = "rename_location", ["locationId"] = created, ["name"] = "BIMproxy test renamed" });
            (await LocationsAsync(client)).Should().Contain(l => l.GetProperty("element").GetProperty("id").GetInt64() == created && l.GetProperty("name").GetString() == "BIMproxy test renamed");
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(renamed), ["idempotencyKey"] = Key("undo-rename") });
            (await LocationsAsync(client)).Should().Contain(l => l.GetProperty("element").GetProperty("id").GetInt64() == created && l.GetProperty("name").GetString() == "BIMproxy test location");

            // 3. The current location cannot be deleted; switching makes the copy current.
            CallToolResult deleteCurrent = await client.CallToolRoutedAsync("run_write_tool", Gateway("set_coordinates", new() { ["operation"] = "delete_location", ["locationId"] = original, ["confirm"] = true, ["idempotencyKey"] = Key("delete-current") }), cancellationToken: Ct);
            deleteCurrent.IsError.Should().BeTrue();
            Text(deleteCurrent).Should().Contain("current");

            _ = await WriteJsonAsync(client, "set_coordinates", new() { ["operation"] = "set_current_location", ["locationId"] = created });
            JsonElement now = (await ReadJsonAsync(client, "get_coordinates", new())).GetProperty("data");
            now.GetProperty("activeLocation").GetProperty("element").GetProperty("id").GetInt64().Should().Be(created.Value);
            _ = await WriteJsonAsync(client, "set_coordinates", new() { ["operation"] = "set_current_location", ["locationId"] = original });

            // 4. Deleting needs confirmation.
            CallToolResult unconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("set_coordinates", new() { ["operation"] = "delete_location", ["locationId"] = created, ["idempotencyKey"] = Key("delete") }), cancellationToken: Ct);
            unconfirmed.IsError.Should().BeTrue();
            Text(unconfirmed).Should().Contain("confirmation_required");
            _ = await WriteJsonAsync(client, "set_coordinates", new() { ["operation"] = "delete_location", ["locationId"] = created, ["confirm"] = true });
            created = null;
            (await LocationsAsync(client)).Should().HaveCount(locationsBefore);
        }
        finally
        {
            JsonElement end = (await ReadJsonAsync(client, "get_coordinates", new())).GetProperty("data");
            if (end.GetProperty("activeLocation").GetProperty("element").GetProperty("id").GetInt64() != original)
            {
                _ = await client.CallToolRoutedAsync("run_write_tool", Gateway("set_coordinates", new() { ["operation"] = "set_current_location", ["locationId"] = original, ["idempotencyKey"] = Key("cleanup-current") }), cancellationToken: Ct);
            }

            if (created is not null)
            {
                _ = await client.CallToolRoutedAsync("run_write_tool", Gateway("set_coordinates", new() { ["operation"] = "delete_location", ["locationId"] = created, ["confirm"] = true, ["idempotencyKey"] = Key("cleanup") }), cancellationToken: Ct);
            }
        }
    }

    private static async Task<int> CountAsync(McpClient client, string kind)
    {
        JsonElement links = await CallJsonAsync(client, "list_links", new() { ["kind"] = kind, ["limit"] = 500 });
        return links.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<List<JsonElement>> LocationsAsync(McpClient client) =>
        (await ReadJsonAsync(client, "get_coordinates", new())).GetProperty("data").GetProperty("locations").EnumerateArray().ToList();
}
