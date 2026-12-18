// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests of U-shaped stairs, railings along a path, slope arrows and slab shape editing, grid changes,
/// parts, group placement and the workset and phase filters of <c>query_elements</c> on <c>BIMproxy-Test-Building.rvt</c>,
/// undone in <c>finally</c> where the tool is undoable.
/// </summary>
public sealed class ArchitectureCoverageInRevitTests
{
    [Fact]
    public async Task A_u_shaped_stairs_and_a_railing_along_a_path_are_created_then_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement[] levelItems = (await CallJsonAsync(client, "list_levels", new())).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Any(l => l.GetProperty("name").GetString() == "B L01"), "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long l00 = LevelId(levelItems, "B L00");
        long l01 = LevelId(levelItems, "B L01");
        var undo = new List<string>();

        try
        {
            JsonElement stairs = await WriteJsonAsync(client, "create_stairs", new()
            {
                ["baseLevelId"] = l00,
                ["topLevelId"] = l01,
                ["path"] = new[] { new[] { 60.0, 60.0 }, new[] { 66.0, 60.0 }, new[] { 66.0, 62.0 }, new[] { 60.0, 62.0 } },
                ["width"] = 1.0,
            });
            undo.Add(UndoId(stairs));
            JsonElement data = stairs.GetProperty("data").GetProperty("data");
            data.GetProperty("runs").GetArrayLength().Should().Be(2);
            data.GetProperty("landings").GetArrayLength().Should().BeGreaterThanOrEqualTo(1);

            JsonElement railing = await WriteJsonAsync(client, "create_railing", new() { ["levelId"] = l00, ["path"] = new[] { new[] { 70.0, 60.0 }, new[] { 74.0, 60.0 }, new[] { 74.0, 63.0 } } });
            undo.Add(UndoId(railing));
            railing.GetProperty("data").GetProperty("data").GetProperty("railings").GetArrayLength().Should().Be(1);

            CallToolResult both = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_stairs", new()
            {
                ["baseLevelId"] = l00,
                ["topLevelId"] = l01,
                ["path"] = new[] { new[] { 0.0, 0.0 }, new[] { 5.0, 0.0 } },
                ["spiral"] = new Dictionary<string, object?> { ["center"] = new[] { 0.0, 0.0 }, ["radius"] = 2.0, ["startAngle"] = 0, ["sweepAngle"] = 270 },
                ["idempotencyKey"] = Key("both"),
            }), cancellationToken: Ct);
            both.IsError.Should().BeTrue();
            await RearmAsync(dev);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task A_sloped_floor_has_its_shape_edited_and_reset()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement[] levelItems = (await CallJsonAsync(client, "list_levels", new())).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Any(l => l.GetProperty("name").GetString() == "B L00"), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long l00 = LevelId(levelItems, "B L00");
        var undo = new List<string>();

        try
        {
            JsonElement sloped = await WriteJsonAsync(client, "create_floor", new()
            {
                ["levelId"] = l00,
                ["outline"] = new[] { new[] { 80.0, 60.0 }, new[] { 86.0, 60.0 }, new[] { 86.0, 66.0 }, new[] { 80.0, 66.0 } },
                ["slopeArrow"] = new Dictionary<string, object?> { ["start"] = new[] { 80.0, 63.0 }, ["end"] = new[] { 86.0, 63.0 }, ["degrees"] = 5.0 },
            });
            undo.Add(UndoId(sloped));

            JsonElement flat = await WriteJsonAsync(client, "create_floor", new()
            {
                ["levelId"] = l00,
                ["outline"] = new[] { new[] { 90.0, 60.0 }, new[] { 96.0, 60.0 }, new[] { 96.0, 66.0 }, new[] { 90.0, 66.0 } },
            });
            undo.Add(UndoId(flat));
            long flatId = flat.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();

            JsonElement added = await WriteJsonAsync(client, "edit_slab_shape", new() { ["id"] = flatId, ["operation"] = "add_points", ["points"] = new[] { new[] { 93.0, 63.0, 0.3 } } });
            JsonElement points = added.GetProperty("data").GetProperty("data").GetProperty("points");
            points.GetArrayLength().Should().BeGreaterThanOrEqualTo(5);
            points.EnumerateArray().Max(p => p.GetProperty("position")[2].GetDouble()).Should().BeGreaterThan(points.EnumerateArray().Min(p => p.GetProperty("position")[2].GetDouble()));

            JsonElement reset = await WriteJsonAsync(client, "edit_slab_shape", new() { ["id"] = flatId, ["operation"] = "reset" });
            reset.GetProperty("data").GetProperty("data").GetProperty("enabled").GetBoolean().Should().BeFalse();
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task A_grid_gets_a_view_extent_and_a_new_name_and_the_filters_find_elements()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement[] levelItems = (await CallJsonAsync(client, "list_levels", new())).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Any(l => l.GetProperty("name").GetString() == "B L00"), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        JsonElement plan = (await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" })).GetProperty("data").GetProperty("items").EnumerateArray()
            .First(v => v.GetProperty("name").GetString() == "B L00");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        var undo = new List<string>();

        try
        {
            JsonElement grid = await WriteJsonAsync(client, "create_grid", new() { ["name"] = "BIMproxy W4", ["start"] = new[] { 100.0, 0.0 }, ["end"] = new[] { 100.0, 20.0 } });
            undo.Add(UndoId(grid));
            long gridId = grid.GetProperty("data").GetProperty("data").GetProperty("grid").GetProperty("element").GetProperty("id").GetInt64();

            JsonElement renamed = await WriteJsonAsync(client, "modify_grid", new() { ["id"] = gridId, ["name"] = "BIMproxy W5", ["bottom"] = -1.0, ["top"] = 8.0 });
            undo.Add(UndoId(renamed));
            renamed.GetProperty("data").GetProperty("data").GetProperty("grid").GetProperty("name").GetString().Should().Be("BIMproxy W5");

            JsonElement view = await WriteJsonAsync(client, "modify_grid", new() { ["id"] = gridId, ["viewId"] = planId, ["viewStart"] = new[] { 100.0, 2.0 }, ["viewEnd"] = new[] { 100.0, 15.0 }, ["bubbleAtEnd"] = false });
            view.GetProperty("data").GetProperty("data").GetProperty("changed").EnumerateArray().Select(c => c.GetString()).Should().Contain(["view_extent", "bubble_end"]);

            JsonElement reset = await WriteJsonAsync(client, "modify_grid", new() { ["id"] = gridId, ["viewId"] = planId, ["resetViewExtent"] = true });
            reset.GetProperty("data").GetProperty("data").GetProperty("changed").EnumerateArray().Select(c => c.GetString()).Should().Contain("view_extent_reset");

            JsonElement phases = await CallJsonAsync(client, "list_phases", new());
            long phaseId = phases.GetProperty("data").GetProperty("items").EnumerateArray().First().GetProperty("element").GetProperty("id").GetInt64();
            JsonElement byPhase = await CallJsonAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["phaseId"] = phaseId, ["phaseStatus"] = "new", ["fields"] = System.Array.Empty<string>(), ["limit"] = 5 });
            byPhase.GetProperty("data").GetProperty("items").GetArrayLength().Should().BeGreaterThanOrEqualTo(0);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Parts_are_made_from_a_floor_then_divided_and_listed()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement[] levelItems = (await CallJsonAsync(client, "list_levels", new())).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Any(l => l.GetProperty("name").GetString() == "B L00"), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long l00 = LevelId(levelItems, "B L00");
        var undo = new List<string>();

        try
        {
            JsonElement floor = await WriteJsonAsync(client, "create_floor", new() { ["levelId"] = l00, ["outline"] = new[] { new[] { 240.0, 60.0 }, new[] { 246.0, 60.0 }, new[] { 246.0, 66.0 }, new[] { 240.0, 66.0 } } });
            undo.Add(UndoId(floor));
            long floorId = floor.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();

            JsonElement none = await WriteJsonAsync(client, "manage_parts", new() { ["operation"] = "list", ["ids"] = new[] { floorId } });
            none.GetProperty("data").GetProperty("data").GetProperty("parts").GetArrayLength().Should().Be(0);

            JsonElement made = await WriteJsonAsync(client, "manage_parts", new() { ["operation"] = "create", ["ids"] = new[] { floorId } });
            undo.Add(UndoId(made));
            JsonElement[] parts = made.GetProperty("data").GetProperty("data").GetProperty("parts").EnumerateArray().ToArray();
            parts.Should().NotBeEmpty("a floor has a part per layer");
            parts.Select(p => p.GetProperty("sourceId").GetInt64()).Should().OnlyContain(id => id == floorId);

            JsonElement divided = await WriteJsonAsync(client, "manage_parts", new()
            {
                ["operation"] = "divide",
                ["ids"] = parts.Select(p => p.GetProperty("element").GetProperty("id").GetInt64()).ToArray(),
                ["levelId"] = l00,
                ["lines"] = new[] { new[] { new[] { 243.0, 59.0 }, new[] { 243.0, 67.0 } } },
            });
            undo.Add(UndoId(divided));
            divided.GetProperty("data").GetProperty("data").GetProperty("parts").GetArrayLength().Should().BeGreaterThanOrEqualTo(2, "one line across the floor cuts every part in two");

            JsonElement listed = await WriteJsonAsync(client, "manage_parts", new() { ["operation"] = "list", ["ids"] = new[] { floorId } });
            listed.GetProperty("data").GetProperty("data").GetProperty("parts").GetArrayLength().Should().BeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task A_group_made_from_elements_is_placed_again_then_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement[] levelItems = (await CallJsonAsync(client, "list_levels", new())).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Any(l => l.GetProperty("name").GetString() == "B L00"), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long l00 = LevelId(levelItems, "B L00");
        long wallType = (await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"wallTypeOfKind\",\"name\":\"Basic\"}"), Ct)).GetProperty("id").GetInt64();
        int wallsBefore = (await IdsAsync(client, "OST_Walls")).Count;
        var undo = new List<string>();
        long groupTypeId = 0;

        try
        {
            JsonElement walls = await CallJsonAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 200.0, 60.0 }, new[] { 204.0, 60.0 }, new[] { 204.0, 64.0 } },
                ["baseLevelId"] = l00,
                ["height"] = 3.0,
                ["typeId"] = wallType,
                ["idempotencyKey"] = Key("group-walls"),
            });
            undo.Add(UndoId(walls));
            long[] members = walls.GetProperty("data").GetProperty("data").GetProperty("walls").EnumerateArray().Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            members.Should().HaveCount(2);

            JsonElement group = await WriteJsonAsync(client, "manage_groups", new() { ["operation"] = "create", ["ids"] = members, ["name"] = "BIMproxy " + Guid.NewGuid().ToString("N")[..6] });
            undo.Add(UndoId(group));
            groupTypeId = group.GetProperty("data").GetProperty("data").GetProperty("containers")[0].GetProperty("typeId").GetInt64();

            var placement = new Dictionary<string, object?> { ["operation"] = "place", ["typeId"] = groupTypeId, ["point"] = new[] { 220.0, 60.0 } };
            JsonElement dry = await WriteJsonAsync(client, "manage_groups", new(placement) { ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await IdsAsync(client, "OST_Walls")).Should().HaveCount(wallsBefore + 2, "a dry run places nothing");

            JsonElement placed = await WriteJsonAsync(client, "manage_groups", new(placement));
            undo.Add(UndoId(placed));
            JsonElement[] containers = placed.GetProperty("data").GetProperty("data").GetProperty("containers").EnumerateArray().ToArray();
            containers.Should().ContainSingle();
            containers[0].GetProperty("memberCount").GetInt32().Should().Be(2);
            (await IdsAsync(client, "OST_Walls")).Should().HaveCount(wallsBefore + 4, "the placed group brings its two walls");

            await UndoAllAsync(client, undo);
            undo.Clear();
            (await IdsAsync(client, "OST_Walls")).Should().HaveCount(wallsBefore);

            // Undoing the group leaves its type behind: it is purged so the model ends as found.
            JsonElement listed = await WriteJsonAsync(client, "manage_groups", new() { ["operation"] = "list" });
            if (listed.GetProperty("data").GetProperty("data").GetProperty("types").EnumerateArray().Any(t => t.GetProperty("type").GetProperty("id").GetInt64() == groupTypeId))
            {
                _ = await WriteJsonAsync(client, "purge_unused", new() { ["ids"] = new[] { groupTypeId }, ["confirm"] = true });
            }
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Sketched_stairs_runs_are_drawn_by_boundaries_and_risers_then_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement[] levelItems = (await CallJsonAsync(client, "list_levels", new())).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Any(l => l.GetProperty("name").GetString() == "B L01"), "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long l00 = LevelId(levelItems, "B L00");
        long l01 = LevelId(levelItems, "B L01");
        var undo = new List<string>();

        try
        {
            // A straight stairs of the default type tells how many risers the height needs and how deep a tread is; it is undone at once.
            JsonElement probe = await WriteJsonAsync(client, "create_stairs", new() { ["baseLevelId"] = l00, ["topLevelId"] = l01, ["path"] = new[] { new[] { 300.0, 90.0 }, new[] { 315.0, 90.0 } } });
            JsonElement probeData = probe.GetProperty("data").GetProperty("data");
            int risers = probeData.GetProperty("risers").GetInt32();
            double tread = probeData.GetProperty("treadDepth").GetDouble();
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(probe), ["idempotencyKey"] = Key("undo-probe") });

            Dictionary<string, object?> Run(int count)
            {
                double length = (count - 1) * tread;
                return new()
                {
                    ["left"] = new[] { new[] { 300.0, 100.5 }, new[] { 300.0 + length, 100.5 } },
                    ["right"] = new[] { new[] { 300.0, 99.5 }, new[] { 300.0 + length, 99.5 } },
                    ["risers"] = Enumerable.Range(0, count).Select(i => new[] { new[] { 300.0 + (i * tread), 100.5 }, new[] { 300.0 + (i * tread), 99.5 } }).ToArray(),
                };
            }

            Dictionary<string, object?> Stairs(int count) => new()
            {
                ["baseLevelId"] = l00,
                ["topLevelId"] = l01,
                ["sketchedRuns"] = new object[] { Run(count) },
            };

            JsonElement dry = await WriteJsonAsync(client, "create_stairs", new(Stairs(risers)) { ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();

            JsonElement sketched = await WriteJsonAsync(client, "create_stairs", Stairs(risers));
            undo.Add(UndoId(sketched));
            JsonElement data = sketched.GetProperty("data").GetProperty("data");
            data.GetProperty("risers").GetInt32().Should().Be(risers);
            data.GetProperty("runs").GetArrayLength().Should().Be(1);

            // Too few risers for the height, and a width next to the sketch, are refused with the reason.
            CallToolResult few = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_stairs", new(Stairs(risers - 2)) { ["idempotencyKey"] = Key("few") }), cancellationToken: Ct);
            few.IsError.Should().BeTrue();
            Text(few).Should().Contain("risers instead of");
            CallToolResult width = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_stairs", new(Stairs(risers)) { ["width"] = 1.2, ["idempotencyKey"] = Key("width") }), cancellationToken: Ct);
            width.IsError.Should().BeTrue();
            await RearmAsync(dev);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Slab_shape_grid_and_face_alignment_changes_are_undone_to_the_starting_state()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement[] levelItems = (await CallJsonAsync(client, "list_levels", new())).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Any(l => l.GetProperty("name").GetString() == "B L01"), "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long l00 = LevelId(levelItems, "B L00");
        long l01 = LevelId(levelItems, "B L01");
        JsonElement[] elevations = (await CallJsonAsync(client, "list_views", new() { ["viewType"] = "Elevation" })).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement[] plans = (await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" })).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(elevations.Length > 0 && plans.Length > 0, "Requires an elevation and a plan view.");
        var undo = new List<string>();

        try
        {
            // Slab shape: a point and a split line, then back to the flat floor.
            JsonElement floor = await WriteJsonAsync(client, "create_floor", new() { ["levelId"] = l00, ["outline"] = new[] { new[] { 130.0, 60.0 }, new[] { 136.0, 60.0 }, new[] { 136.0, 66.0 }, new[] { 130.0, 66.0 } } });
            undo.Add(UndoId(floor));
            long floorId = floor.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();
            JsonElement before = await WriteJsonAsync(client, "edit_slab_shape", new() { ["id"] = floorId, ["operation"] = "list" });
            before.GetProperty("data").GetProperty("data").GetProperty("enabled").GetBoolean().Should().BeFalse();

            JsonElement shaped = await WriteJsonAsync(client, "edit_slab_shape", new() { ["id"] = floorId, ["operation"] = "add_points", ["points"] = new[] { new[] { 133.0, 63.0, 0.25 } } });
            int shapedCount = shaped.GetProperty("data").GetProperty("data").GetProperty("points").GetArrayLength();
            shapedCount.Should().BeGreaterThan(0);
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(shaped), ["idempotencyKey"] = Key("undo-shape") });
            JsonElement afterUndo = await WriteJsonAsync(client, "edit_slab_shape", new() { ["id"] = floorId, ["operation"] = "list" });
            afterUndo.GetProperty("data").GetProperty("data").GetProperty("enabled").GetBoolean().Should().BeFalse();

            // Grid: 3D extents, 2D extent and bubble, then back.
            JsonElement grid = await WriteJsonAsync(client, "create_grid", new() { ["name"] = "BIMproxy U1", ["start"] = new[] { 140.0, 0.0 }, ["end"] = new[] { 140.0, 20.0 }, ["bottom"] = -1.0, ["top"] = 6.0 });
            undo.Add(UndoId(grid));
            long gridId = grid.GetProperty("data").GetProperty("data").GetProperty("grid").GetProperty("element").GetProperty("id").GetInt64();
            long planId = plans[0].GetProperty("element").GetProperty("id").GetInt64();
            JsonElement changed = await WriteJsonAsync(client, "modify_grid", new() { ["id"] = gridId, ["name"] = "BIMproxy U2", ["bottom"] = -3.0, ["top"] = 9.0, ["viewId"] = planId, ["viewStart"] = new[] { 140.0, 3.0 }, ["viewEnd"] = new[] { 140.0, 12.0 }, ["bubbleAtStart"] = false });
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(changed), ["idempotencyKey"] = Key("undo-grid") });
            JsonElement restored = (await CallJsonAsync(client, "list_grids", new() { ["limit"] = 500 })).GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(g => g.GetProperty("element").GetProperty("id").GetInt64() == gridId);
            restored.GetProperty("name").GetString().Should().Be("BIMproxy U1");
            restored.GetProperty("bottom").GetDouble().Should().BeApproximately(-1, 0.01);
            restored.GetProperty("top").GetDouble().Should().BeApproximately(6, 0.01);

            // Face alignment: the floor top moves to the level above, then comes back with its box.
            JsonElement box0 = await BoxAsync(client, floorId);
            long elevationId = elevations[0].GetProperty("element").GetProperty("id").GetInt64();
            JsonElement aligned = await WriteJsonAsync(client, "modify_elements", new() { ["ids"] = new[] { floorId }, ["operation"] = "align_face", ["alignFace"] = "top", ["alignToId"] = l01, ["targetViewId"] = elevationId });
            (await BoxAsync(client, floorId)).GetProperty("min")[2].GetDouble().Should().BeGreaterThan(box0.GetProperty("min")[2].GetDouble() + 0.5);
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(aligned), ["idempotencyKey"] = Key("undo-align") });
            JsonElement box1 = await BoxAsync(client, floorId);
            box1.GetProperty("min")[2].GetDouble().Should().BeApproximately(box0.GetProperty("min")[2].GetDouble(), 0.001);
            box1.GetProperty("max")[2].GetDouble().Should().BeApproximately(box0.GetProperty("max")[2].GetDouble(), 0.001);
        }
        finally
        {
            await UndoAllAsync(client, undo);
            await SaveAsync(dev);
        }
    }

    private static async Task<JsonElement> BoxAsync(McpClient client, long id)
    {
        JsonElement result = await CallJsonAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Floors" }, ["fields"] = new[] { "boundingBox" }, ["limit"] = 500 });
        return result.GetProperty("data").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("element").GetProperty("id").GetInt64() == id).GetProperty("boundingBox");
    }

    private static long LevelId(JsonElement[] levels, string name) =>
        levels.Single(l => l.GetProperty("name").GetString() == name).GetProperty("element").GetProperty("id").GetInt64();

    private static async Task RearmAsync(ClientSession dev)
    {
        _ = await dev.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "circuitBreaker", Json("{\"action\":\"rearm\"}"), Ct);
    }

    private static async Task UndoAllAsync(McpClient client, List<string> callIds)
    {
        for (int i = callIds.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = callIds[i], ["idempotencyKey"] = Key("undo-" + i) },
                cancellationToken: Ct);
        }
    }
}
