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
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for the view, sheet, room and schedule settings: polygon crop, shadows, revision
/// numbering, area computation, schedule fonts and unit formats, colour schemes, legend components and guide grids.
/// Each test undoes what it changed.
/// </summary>
public sealed class ViewsAndDocumentsGapsInRevitTests
{
    [Fact]
    public async Task A_polygon_crop_and_shadows_in_a_plan_are_set_read_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long planId = await PlanIdAsync(client);
        var undo = new List<string>();
        await SaveAsync(dev);
        try
        {
            JsonElement shaped = await WriteAsync(client, undo, "set_crop_region", new()
            {
                ["viewId"] = planId,
                ["shape"] = new[] { new[] { 0.0, 0.0 }, new[] { 12.0, 0.0 }, new[] { 12.0, 6.0 }, new[] { 6.0, 9.0 }, new[] { 0.0, 6.0 } },
            });
            shaped.GetProperty("shaped").GetBoolean().Should().BeTrue();
            shaped.GetProperty("active").GetBoolean().Should().BeTrue();

            JsonElement flat = await WriteAsync(client, undo, "set_crop_region", new() { ["viewId"] = planId, ["removeShape"] = true });
            flat.GetProperty("shaped").GetBoolean().Should().BeFalse();

            JsonElement properties = await WriteAsync(client, undo, "set_view_properties", new() { ["viewIds"] = new[] { planId }, ["shadows"] = true });
            properties.GetProperty("views")[0].GetProperty("changed").EnumerateArray().Select(c => c.GetString()).Should().Contain("shadows");
            JsonElement settings = await CallJsonAsync(client, "run_tool", Gateway("get_view_settings", new() { ["viewId"] = planId }));
            settings.GetProperty("data").GetProperty("view").GetProperty("shadows").GetBoolean().Should().BeTrue();
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Revision_numbering_and_sequences_and_area_computation_are_set_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await PlanIdAsync(client);
        var undo = new List<string>();
        await SaveAsync(dev);
        try
        {
            JsonElement current = await WriteAsync(client, undo, "manage_revisions", new() { ["operation"] = "set_numbering" });
            string before = current.GetProperty("settings").GetProperty("numbering").GetString()!;
            string other = before == "perSheet" ? "perProject" : "perSheet";
            JsonElement changed = await WriteAsync(client, undo, "manage_revisions", new() { ["operation"] = "set_numbering", ["numbering"] = other });
            changed.GetProperty("settings").GetProperty("numbering").GetString().Should().Be(other);

            JsonElement sequence = await WriteAsync(client, undo, "manage_revisions", new()
            {
                ["operation"] = "create_sequence",
                ["sequenceName"] = "BIMproxy test letters",
                ["characters"] = new[] { "A", "B", "C" },
            });
            sequence.GetProperty("settings").GetProperty("sequences").EnumerateArray()
                .Should().Contain(s => s.GetProperty("kind").GetString() == "alphanumeric");

            JsonElement areasBefore = await CallJsonAsync(client, "run_tool", Gateway("list_areas", new() { ["limit"] = 1 }));
            bool volumes = areasBefore.GetProperty("data").GetProperty("computation").GetProperty("computeVolumes").GetBoolean();
            JsonElement computed = await WriteAsync(client, undo, "manage_areas", new()
            {
                ["operation"] = "set_computation",
                ["computeVolumes"] = !volumes,
                ["roomBoundary"] = "center",
            });
            computed.GetProperty("computation").GetProperty("computeVolumes").GetBoolean().Should().Be(!volumes);
            computed.GetProperty("computation").GetProperty("roomBoundary").GetString().Should().Be("center");

            await UndoAllAsync(client, undo);
            JsonElement after = await CallJsonAsync(client, "run_tool", Gateway("list_areas", new() { ["limit"] = 1 }));
            after.GetProperty("data").GetProperty("computation").GetProperty("computeVolumes").GetBoolean().Should().Be(volumes);
            JsonElement numbering = await WriteAsync(client, undo, "manage_revisions", new() { ["operation"] = "set_numbering" });
            numbering.GetProperty("settings").GetProperty("numbering").GetString().Should().Be(before);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task A_schedule_takes_a_font_a_unit_format_and_a_title_style_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await PlanIdAsync(client);
        var undo = new List<string>();
        await SaveAsync(dev);
        try
        {
            JsonElement created = await WriteAsync(client, undo, "create_schedule", new()
            {
                ["category"] = "Walls",
                ["name"] = "BIMproxy test style",
                ["fields"] = new[] { "ALL_MODEL_MARK", "CURVE_ELEM_LENGTH" },
            });
            long scheduleId = created.GetProperty("schedule").GetProperty("id").GetInt64();

            JsonElement edited = await WriteAsync(client, undo, "edit_schedule", new()
            {
                ["scheduleId"] = scheduleId,
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?> { ["action"] = "update_field", ["fieldIndex"] = 1, ["fontName"] = "Arial", ["fontSizePt"] = 10.0, ["bold"] = true, ["textColor"] = "#224466", ["unit"] = "millimeters", ["symbol"] = "mm", ["accuracy"] = 1.0 },
                },
            });
            edited.GetProperty("changeCount").GetInt32().Should().Be(1);

            // The title and headings are styled (a refusal would mean their cells were not found), then the undo puts them back.
            JsonElement styled = await WriteAsync(client, undo, "edit_schedule", new()
            {
                ["scheduleId"] = scheduleId,
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?> { ["action"] = "set_style", ["target"] = "headings", ["bold"] = true, ["backgroundColor"] = "#EEEEEE" },
                    new Dictionary<string, object?> { ["action"] = "set_style", ["target"] = "title", ["fontSizePt"] = 14.0 },
                },
            });
            styled.GetProperty("changeCount").GetInt32().Should().Be(2);
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = undo[^1], ["idempotencyKey"] = Key("undo-style") });
            undo.RemoveAt(undo.Count - 1);
            _ = await WriteAsync(client, undo, "edit_schedule", new()
            {
                ["scheduleId"] = scheduleId,
                ["changes"] = new object[] { new Dictionary<string, object?> { ["action"] = "set_style", ["target"] = "headings", ["italic"] = true } },
            });

            JsonElement data = await CallJsonAsync(client, "run_tool", Gateway("get_schedule_data", new() { ["scheduleId"] = scheduleId, ["limit"] = 5 }));
            AssertNoCanary(data.GetRawText(), "get_schedule_data");
            string rawRefused = await RefusedAsync(client, "edit_schedule", new()
            {
                ["scheduleId"] = scheduleId,
                ["changes"] = new object[] { new Dictionary<string, object?> { ["action"] = "update_field", ["fieldIndex"] = 0, ["unit"] = "millimeters" } },
            });
            rawRefused.Should().Contain("not a measurable");
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Colour_schemes_are_listed_and_a_copy_is_edited_applied_and_given_a_legend()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long planId = await PlanIdAsync(client);
        JsonElement listed = await CallJsonAsync(client, "run_tool", Gateway("list_color_fill_schemes", new() { ["category"] = "OST_Rooms", ["viewId"] = planId }));
        JsonElement[] schemes = listed.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(schemes.Length > 0, "The model has no room colour scheme.");
        var undo = new List<string>();
        await SaveAsync(dev);
        try
        {
            long sourceId = schemes[0].GetProperty("element").GetProperty("id").GetInt64();
            JsonElement copy = await WriteAsync(client, undo, "manage_color_fill", new() { ["operation"] = "create", ["schemeId"] = sourceId, ["name"] = "BIMproxy test scheme" });
            long copyId = copy.GetProperty("scheme").GetProperty("element").GetProperty("id").GetInt64();

            JsonElement modified = await WriteAsync(client, undo, "manage_color_fill", new()
            {
                ["operation"] = "modify",
                ["schemeId"] = copyId,
                ["title"] = "BIMproxy test legend",
                ["parameter"] = "ROOM_NAME",
                ["entries"] = new object[]
                {
                    new Dictionary<string, object?> { ["value"] = "Bureau", ["color"] = "#33AA55", ["caption"] = "Offices" },
                    new Dictionary<string, object?> { ["value"] = "Salle", ["color"] = "#CC5533" },
                },
            });
            modified.GetProperty("scheme").GetProperty("entries").GetArrayLength().Should().BeGreaterThanOrEqualTo(2);

            JsonElement applied = await WriteAsync(client, undo, "manage_color_fill", new()
            {
                ["operation"] = "apply",
                ["schemeId"] = copyId,
                ["viewId"] = planId,
                ["legendPoint"] = new[] { 0.0, -3.0 },
            });
            applied.GetProperty("legend").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
            JsonElement inView = await CallJsonAsync(client, "run_tool", Gateway("list_color_fill_schemes", new() { ["viewId"] = planId, ["limit"] = 1 }));
            inView.GetProperty("data").GetProperty("appliedSchemeIds").EnumerateArray().Select(i => i.GetInt64()).Should().Contain(copyId);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task A_legend_is_duplicated_and_filled_and_a_sheet_takes_a_guide_grid_when_the_model_has_them()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await PlanIdAsync(client);
        JsonElement legends = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "Legend" });
        JsonElement[] legendViews = legends.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        List<long> grids = await IdsAsync(client, "OST_GuideGrid");
        Assert.SkipUnless(legendViews.Length > 0 || grids.Count > 0, "The model has no legend and no guide grid: the Revit API creates neither.");
        var undo = new List<string>();
        await SaveAsync(dev);
        try
        {
            if (legendViews.Length > 0)
            {
                JsonElement copy = await WriteAsync(client, undo, "duplicate_view", new() { ["viewId"] = legendViews[0].GetProperty("element").GetProperty("id").GetInt64(), ["name"] = "BIMproxy test legend" });
                long legendId = copy.GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();
                JsonElement types = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Doors", ["limit"] = 1 });
                long typeId = types.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
                JsonElement placed = await WriteAsync(client, undo, "place_legend_component", new() { ["viewId"] = legendId, ["typeId"] = typeId, ["point"] = new[] { 0.1, 0.1 } });
                placed.GetProperty("component").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
            }

            if (grids.Count > 0)
            {
                JsonElement sheet = await WriteAsync(client, undo, "create_sheet", new() { ["number"] = "A-9GG", ["name"] = "BIMproxy test guide grid" });
                long sheetId = sheet.GetProperty("sheet").GetProperty("element").GetProperty("id").GetInt64();
                JsonElement assigned = await WriteAsync(client, undo, "manage_sheets", new() { ["operation"] = "assign_guide_grid", ["sheetIds"] = new[] { sheetId }, ["guideGridId"] = grids[0] });
                assigned.GetProperty("changedCount").GetInt32().Should().Be(1);
            }
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task A_linked_model_is_shown_with_its_own_detail_level_in_a_plan_then_reset()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long planId = await PlanIdAsync(client);
        string? source = FindLinkModel();
        Assert.SkipUnless(source is not null, "Requires tests/models/BIMproxy-Test-Link.rvt.");
        string folder = Path.Combine(TestInstance.OutputFolder, "bimproxy-test-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(folder);
        File.Copy(source!, Path.Combine(folder, "BIMproxy-Link-Copy.rvt"));
        JsonElement previous = await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct);
        string previousFolders = previous.GetProperty("folders").GetRawText();
        long? linkType = null;
        var undo = new List<string>();
        await SaveAsync(dev);
        try
        {
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[{\"alias\":\"liens\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":false}]}"), Ct);
            JsonElement linked = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "link_revit", ["folder"] = "liens", ["path"] = "BIMproxy-Link-Copy.rvt", ["placement"] = "origin" });
            JsonElement data = linked.GetProperty("data").GetProperty("data");
            linkType = data.GetProperty("linkType").GetProperty("id").GetInt64();
            long instance = data.GetProperty("instance").GetProperty("id").GetInt64();

            JsonElement custom = await WriteAsync(client, undo, "set_view_properties", new()
            {
                ["viewIds"] = new[] { planId },
                ["linkDisplays"] = new object[] { new Dictionary<string, object?> { ["linkId"] = instance, ["mode"] = "custom", ["detailLevel"] = "fine" } },
            });
            custom.GetProperty("views")[0].GetProperty("changed").EnumerateArray().Select(c => c.GetString()).Should().Contain("link:" + instance);
            JsonElement links = (await CallJsonAsync(client, "run_tool", Gateway("get_view_settings", new() { ["viewId"] = planId }))).GetProperty("data").GetProperty("view").GetProperty("links");
            links.EnumerateArray().Should().Contain(l => l.GetProperty("linkId").GetInt64() == instance && l.GetProperty("mode").GetString() == "custom" && l.GetProperty("detailLevel").GetString() == "fine");

            _ = await WriteAsync(client, undo, "set_view_properties", new()
            {
                ["viewIds"] = new[] { planId },
                ["linkDisplays"] = new object[] { new Dictionary<string, object?> { ["linkId"] = instance, ["mode"] = "reset" } },
            });
            JsonElement after = (await CallJsonAsync(client, "run_tool", Gateway("get_view_settings", new() { ["viewId"] = planId }))).GetProperty("data").GetProperty("view");
            (after.TryGetProperty("links", out JsonElement remaining) ? remaining.EnumerateArray().Count(l => l.GetProperty("linkId").GetInt64() == instance) : 0).Should().Be(0);

            await UndoAllAsync(client, undo);
            JsonElement undone = (await CallJsonAsync(client, "run_tool", Gateway("get_view_settings", new() { ["viewId"] = planId }))).GetProperty("data").GetProperty("view");
            (undone.TryGetProperty("links", out JsonElement restored) ? restored.EnumerateArray().Count(l => l.GetProperty("linkId").GetInt64() == instance) : 0).Should().Be(0);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            if (linkType is { } id)
            {
                _ = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("manage_links", new() { ["operation"] = "remove", ["linkTypeId"] = id, ["confirm"] = true, ["idempotencyKey"] = Key("cleanup-link") }),
                    cancellationToken: Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string? FindLinkModel()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "tests", "models", "BIMproxy-Test-Link.rvt");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<long> PlanIdAsync(McpClient client)
    {
        JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan B L01).");
        return plan.GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<JsonElement> WriteAsync(McpClient client, List<string> undo, string tool, Dictionary<string, object?> arguments)
    {
        JsonElement result = await WriteJsonAsync(client, tool, arguments);
        if (result.GetProperty("data").TryGetProperty("undo", out JsonElement undoInfo) && undoInfo.TryGetProperty("callId", out _))
        {
            undo.Add(UndoId(result));
        }

        return result.GetProperty("data").GetProperty("data");
    }

    private static async Task<string> RefusedAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key("refused-" + tool);
        ModelContextProtocol.Protocol.CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway(tool, arguments), cancellationToken: Ct);
        result.IsError.Should().BeTrue();
        return Text(result);
    }

    private static async Task UndoAllAsync(McpClient client, List<string> undo)
    {
        for (int i = undo.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = undo[i], ["idempotencyKey"] = Key("undo-" + i) },
                cancellationToken: Ct);
        }

        undo.Clear();
    }
}
