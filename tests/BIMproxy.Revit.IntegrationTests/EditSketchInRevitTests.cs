// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: <c>edit_sketch</c> on floors, a footprint roof with four walls attached and a profile wall of
/// <c>BIMproxy-Test-School.rvt</c>. The sketch is read back with <c>get_sketch</c>; areas come from Revit. The first test is the
/// question the tool rests on: a sketch edit started inside the transaction group of the write pipeline, which a dry run and a
/// failure must roll back. Everything is drawn 1,300 m or more from the school and removed at the end. Levels are found by
/// elevation and elements by category: nothing depends on the language of Revit.
/// </summary>
public sealed class EditSketchInRevitTests
{
    private const double AreaTolerance = 0.01;
    private const double Tolerance = 0.002;
    private const double SlopeTolerance = 0.1;

    // The reason edit_sketch makes a footprint roof again: Revit refuses the sketch edit scope for the roof of the school wing, and a
    // direct move of its profile curves is rolled back by Revit (the roof sketch is then invalid). Nothing is kept by the probe.
    [Fact]
    public async Task Revit_refuses_both_ways_of_editing_the_sketch_of_the_wing_roof_in_place()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        using ClientSession dev = await AcceptanceSupport.ConnectDevAsync();
        JsonElement? found = null;
        try
        {
            found = await dev.Connection.SendRequestAsync(
                IpcProtocol.DevMethodPrefix + "roofSketchProbe",
                JsonDocument.Parse("{\"mark\":\"SC-WING-ROOF\",\"shiftMetres\":1.2}").RootElement.Clone(),
                TestContext.Current.CancellationToken);
        }
        catch (JsonRpcException ex) when (ex.Message.Contains("No footprint roof", StringComparison.Ordinal))
        {
            // Another model is open: the probe found no wing roof and touched nothing.
        }

        Assert.SkipUnless(found is not null, "Requires BIMproxy-Test-School.rvt (footprint roof SC-WING-ROOF).");
        JsonElement probe = found!.Value;

        probe.GetProperty("sketchEditSupported").GetBoolean().Should().BeFalse("Revit does not let this roof's sketch be edited through SketchEditScope");
        probe.GetProperty("curvesMoved").GetInt32().Should().Be(3, "the west edge and its two neighbours");
        probe.GetProperty("directEditStatus").GetString().Should().Be("RolledBack", "Revit rejects the roof sketch left by a direct curve edit");
        probe.GetProperty("roofStillExists").GetBoolean().Should().BeTrue();
        probe.GetProperty("areaSquareMetres").GetDouble().Should().BeApproximately(288, AreaTolerance, "nothing was kept");
    }

    [Fact]
    public async Task A_dry_run_edits_inside_the_group_and_rolls_it_back_so_the_sketch_is_untouched()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            long floor = await CreateFloorAsync(client, level, [[1300, 2000], [1306, 2000], [1306, 2004], [1300, 2004]], cleanup);
            JsonElement[][] before = await LoopsAsync(client, floor);
            double areaBefore = await AreaAsync(client, floor);

            Dictionary<string, object?> dry = Edit(floor, [[1300, 2000], [1310, 2000], [1310, 2004], [1300, 2004]]);
            dry["dryRun"] = true;
            JsonElement preview = await CallSuccessAsync(client, "edit_sketch", dry);

            preview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            JsonElement result = preview.GetProperty("data").GetProperty("data");
            result.GetProperty("areaBefore").GetDouble().Should().BeApproximately(24, AreaTolerance);
            result.GetProperty("areaAfter").GetDouble().Should().BeApproximately(40, AreaTolerance, "the preview reads the sketch before it rolls back");
            JsonElement[][] after = await LoopsAsync(client, floor);
            Same(after, before);
            (await AreaAsync(client, floor)).Should().BeApproximately(areaBefore, AreaTolerance, "the dry run changed nothing");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Moving_one_edge_of_a_floor_keeps_the_same_element_and_the_area_follows_the_formula()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        long floorsBefore = await CountAsync(client, "OST_Floors");
        var cleanup = new List<long>();
        try
        {
            long floor = await CreateFloorAsync(client, level, [[1320, 2000], [1326, 2000], [1326, 2004], [1320, 2004]], cleanup);

            // The east edge moves 3 m east: 9 m by 4 m.
            JsonElement response = await CallSuccessAsync(client, "edit_sketch", Edit(floor, [[1320, 2000], [1329, 2000], [1329, 2004], [1320, 2004]]));

            AssertNoWarnings(response);
            JsonElement result = response.GetProperty("data").GetProperty("data");
            result.GetProperty("areaBefore").GetDouble().Should().BeApproximately(24, AreaTolerance);
            result.GetProperty("areaAfter").GetDouble().Should().BeApproximately(36, AreaTolerance);
            result.GetProperty("kept").GetArrayLength().Should().Be(0, "nothing was attached to the floor");
            JsonElement sketch = result.GetProperty("sketch");
            sketch.GetProperty("element").GetProperty("id").GetInt64().Should().Be(floor, "the same element");
            sketch.GetProperty("kind").GetString().Should().Be("floor");
            JsonElement[] loop = [.. sketch.GetProperty("loops")[0].EnumerateArray()];
            loop.Should().HaveCount(4);
            loop.Max(c => c.GetProperty("end")[0].GetDouble()).Should().BeApproximately(1329, Tolerance);
            (await CountAsync(client, "OST_Floors")).Should().Be(floorsBefore + 1, "the floor was edited, not recreated");
            (await AreaAsync(client, floor)).Should().BeApproximately(36, AreaTolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task An_arc_and_a_hole_are_added_in_place_and_the_sketch_returns_an_arc_and_two_loops()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            long floor = await CreateFloorAsync(client, level, [[1340, 2000], [1344, 2000], [1344, 2006], [1340, 2006]], cleanup);

            // The east edge becomes a half circle of radius 3 and a 2 m by 2 m hole opens in the rectangle.
            Dictionary<string, object?> edit = Edit(floor, [[1340, 2000], [1344, 2000], [1344, 2006], [1340, 2006]]);
            edit["arcs"] = new[] { new Dictionary<string, object?> { ["segment"] = 2, ["through"] = new[] { 1347.0, 2003.0 } } };
            edit["holes"] = new[] { new Dictionary<string, object?> { ["outline"] = new[] { new[] { 1341.0, 2002.0 }, new[] { 1343.0, 2002.0 }, new[] { 1343.0, 2004.0 }, new[] { 1341.0, 2004.0 } } } };
            JsonElement response = await CallSuccessAsync(client, "edit_sketch", edit);

            AssertNoWarnings(response);
            JsonElement result = response.GetProperty("data").GetProperty("data");
            result.GetProperty("areaAfter").GetDouble().Should().BeApproximately(24 + (4.5 * Math.PI) - 4, AreaTolerance);
            JsonElement[][] loops = [.. result.GetProperty("sketch").GetProperty("loops").EnumerateArray().Select(l => l.EnumerateArray().ToArray())];
            loops.Should().HaveCount(2, "the outer loop and the hole");
            loops[0].Should().HaveCount(4);
            JsonElement arc = loops[0].Single(c => c.GetProperty("kind").GetString() == "arc");
            arc.GetProperty("radius").GetDouble().Should().BeApproximately(3, Tolerance);
            Xy(arc.GetProperty("center")).Should().Be((1344.0, 2003.0), "a true arc, not a polyline");
            loops[1].Should().HaveCount(4);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_roof_grows_with_its_four_walls_still_attached_and_kept_lists_them_and_the_slopes_stay()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long[] walls = (await CreateRoomWallsAsync(client, scene, [[1400, 2000], [1408, 2000], [1408, 2006], [1400, 2006]], cleanup)).ToArray();
            long roof = await CreateHipRoofAsync(client, scene.Level, [[1398, 1998], [1412, 1998], [1412, 2008], [1398, 2008]], cleanup);
            _ = await CallSuccessAsync(client, "modify_wall", new Dictionary<string, object?> { ["ids"] = walls, ["attachTop"] = new[] { roof }, ["idempotencyKey"] = NewKey("attach") });
            double areaBefore = await AreaAsync(client, roof);

            // The east side moves 2 m east.
            // Remaking the roof deletes the old one: it always asks for a confirmation.
            JsonElement response = await CallSuccessAsync(client, "edit_sketch", With(Edit(roof, [[1398, 1998], [1414, 1998], [1414, 2008], [1398, 2008]]), "confirm", true));

            AssertNoWarnings(response);
            JsonElement result = response.GetProperty("data").GetProperty("data");
            long edited = Track(result, roof, cleanup);
            result.GetProperty("kept").EnumerateArray().Select(e => e.GetInt64()).Should().BeEquivalentTo(walls, "the four walls are still attached");
            result.GetProperty("areaAfter").GetDouble().Should().BeGreaterThan(areaBefore);
            JsonElement sketch = result.GetProperty("sketch");
            sketch.GetProperty("kind").GetString().Should().Be("roof_footprint");
            JsonElement[] edges = [.. sketch.GetProperty("loops")[0].EnumerateArray()];
            edges.Should().HaveCount(4);
            edges.Should().OnlyContain(c => c.GetProperty("definesSlope").GetBoolean(), "the slopes were kept, the moved edge takes the one it replaces");
            edges.Should().OnlyContain(c => Math.Abs(c.GetProperty("slopeDegrees").GetDouble() - 30) < SlopeTolerance);

            foreach (long wall in walls)
            {
                JsonElement summary = (await CallSuccessAsync(client, "modify_wall", new Dictionary<string, object?> { ["ids"] = new[] { wall }, ["baseOffset"] = 0.0, ["dryRun"] = true, ["idempotencyKey"] = NewKey("probe") }))
                    .GetProperty("data").GetProperty("data").GetProperty("walls")[0];
                summary.GetProperty("attachedTop").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(edited);
            }
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_roof_edge_loses_its_slope_when_edges_says_so_and_the_others_keep_theirs()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            double[][] outline = [[1440, 2000], [1450, 2000], [1450, 2008], [1440, 2008]];
            long roof = await CreateHipRoofAsync(client, level, outline, cleanup);

            // Segment 1 is the south edge, from the first point to the second.
            Dictionary<string, object?> edit = Edit(roof, outline);
            edit["edges"] = new[] { new Dictionary<string, object?> { ["segment"] = 1, ["slopeDegrees"] = 0 } };
            edit["confirm"] = true;
            JsonElement response = await CallSuccessAsync(client, "edit_sketch", edit);

            AssertNoWarnings(response);
            _ = Track(response.GetProperty("data").GetProperty("data"), roof, cleanup);
            JsonElement[] edges = [.. response.GetProperty("data").GetProperty("data").GetProperty("sketch").GetProperty("loops")[0].EnumerateArray()];
            JsonElement south = edges.Single(c => Math.Abs(c.GetProperty("start")[1].GetDouble() - 2000) < Tolerance && Math.Abs(c.GetProperty("end")[1].GetDouble() - 2000) < Tolerance);
            south.GetProperty("definesSlope").GetBoolean().Should().BeFalse("segment 1 lost its slope");
            edges.Where(c => c.GetRawText() != south.GetRawText()).Should().HaveCount(3)
                .And.OnlyContain(c => c.GetProperty("definesSlope").GetBoolean() && Math.Abs(c.GetProperty("slopeDegrees").GetDouble() - 30) < SlopeTolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_wall_profile_is_redrawn_in_place_and_the_new_top_is_where_it_was_asked()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement created = await CallSuccessAsync(
                client,
                "create_wall",
                new Dictionary<string, object?>
                {
                    ["points"] = new[] { new[] { 1500.0, 2000.0 }, new[] { 1508.0, 2000.0 } },
                    ["typeId"] = scene.WallType,
                    ["baseLevelId"] = scene.Level,
                    ["profile"] = new[] { new[] { 0.0, 0.0 }, new[] { 8.0, 0.0 }, new[] { 8.0, 3.0 }, new[] { 4.0, 4.5 }, new[] { 0.0, 3.0 } },
                    ["idempotencyKey"] = NewKey("profile-wall"),
                });
            // Only the wall: its profile sketch goes with it, and the edit replaces the sketch elements Created lists.
            long wall = Created(created).First();
            cleanup.Add(wall);

            JsonElement response = await CallSuccessAsync(
                client,
                "edit_sketch",
                new Dictionary<string, object?>
                {
                    ["id"] = wall,
                    ["profile"] = new[] { new[] { 0.0, 0.0 }, new[] { 8.0, 0.0 }, new[] { 8.0, 3.0 }, new[] { 4.0, 5.0 }, new[] { 0.0, 3.0 } },
                    ["idempotencyKey"] = NewKey("edit"),
                });

            AssertNoWarnings(response);
            JsonElement sketch = response.GetProperty("data").GetProperty("data").GetProperty("sketch");
            sketch.GetProperty("element").GetProperty("id").GetInt64().Should().Be(wall);
            sketch.GetProperty("kind").GetString().Should().Be("wall_profile");
            JsonElement[] curves = [.. sketch.GetProperty("loops")[0].EnumerateArray()];
            curves.Should().HaveCount(5);
            curves.Max(c => c.GetProperty("end")[2].GetDouble()).Should().BeApproximately(scene.Elevation + 5, Tolerance, "the apex moved from 4.5 m to 5 m above the base");
            response.GetProperty("data").GetProperty("data").GetProperty("areaAfter").GetDouble().Should().BeGreaterThan(response.GetProperty("data").GetProperty("data").GetProperty("areaBefore").GetDouble());
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Each_refusal_comes_before_revit_with_its_hint_and_changes_nothing()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long floor = await CreateFloorAsync(client, scene.Level, [[1520, 2000], [1526, 2000], [1526, 2004], [1520, 2004]], cleanup);
            JsonElement[][] before = await LoopsAsync(client, floor);
            double[][] bowtie = [[1520, 2000], [1526, 2004], [1526, 2000], [1520, 2004]];
            double[][] square = [[1520, 2000], [1526, 2000], [1526, 2004], [1520, 2004]];

            (string Name, Dictionary<string, object?> Arguments)[] cases =
            [
                ("an outline that crosses itself", Edit(floor, bowtie)),
                ("an outline of two points", Edit(floor, [[1520, 2000], [1526, 2000]])),
                ("no outline", new Dictionary<string, object?> { ["id"] = floor, ["idempotencyKey"] = NewKey("refusal") }),
                ("a profile on a floor", With(Edit(floor, square), "profile", new[] { new[] { 0.0, 0.0 }, new[] { 4.0, 0.0 }, new[] { 4.0, 3.0 } })),
                ("edges on a floor", With(Edit(floor, square), "edges", new[] { new Dictionary<string, object?> { ["segment"] = 1, ["slopeDegrees"] = 10 } })),
                ("a hole outside the outline", With(Edit(floor, square), "holes", new[] { new Dictionary<string, object?> { ["outline"] = new[] { new[] { 1540.0, 2000.0 }, new[] { 1542.0, 2000.0 }, new[] { 1542.0, 2002.0 } } } })),
                ("an arc on a segment that does not exist", With(Edit(floor, square), "arcs", new[] { new Dictionary<string, object?> { ["segment"] = 9, ["through"] = new[] { 1523.0, 1999.0 } } })),
                ("an element that is not in the document", Edit(999999999, square)),
                ("a level, which has no sketch", Edit(scene.Level, square)),
            ];

            foreach ((string name, Dictionary<string, object?> arguments) in cases)
            {
                await RearmCircuitBreakerAsync();
                CallToolResult result = await client.CallToolRoutedAsync("edit_sketch", arguments, cancellationToken: TestContext.Current.CancellationToken);
                result.IsError.Should().BeTrue(name);
                using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
                JsonElement failure = document.RootElement.GetProperty("error");
                failure.GetProperty("code").GetString().Should().Be("invalid_arguments", name);
                failure.GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace(name);
            }

            Same(await LoopsAsync(client, floor), before);
            (await AreaAsync(client, floor)).Should().BeApproximately(24, AreaTolerance, "a refusal changes nothing");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Undo_puts_back_the_previous_loops_of_a_floor_and_the_loops_and_slopes_of_a_roof()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            long floor = await CreateFloorAsync(client, level, [[1540, 2000], [1546, 2000], [1546, 2004], [1540, 2004]], cleanup);
            JsonElement[][] floorBefore = await LoopsAsync(client, floor);
            JsonElement floorEdit = await CallSuccessAsync(client, "edit_sketch", Edit(floor, [[1540, 2000], [1550, 2000], [1550, 2006], [1540, 2006]]));
            (await AreaAsync(client, floor)).Should().BeApproximately(60, AreaTolerance);

            await UndoAsync(client, floorEdit);

            Same(await LoopsAsync(client, floor), floorBefore);
            (await AreaAsync(client, floor)).Should().BeApproximately(24, AreaTolerance);

            double[][] outline = [[1560, 2000], [1570, 2000], [1570, 2008], [1560, 2008]];
            long[] roofsBefore = await RoofIdsAsync(client);
            long roof = await CreateHipRoofAsync(client, level, outline, cleanup);
            JsonElement[][] roofBefore = await LoopsAsync(client, roof);
            Dictionary<string, object?> change = Edit(roof, [[1560, 2000], [1574, 2000], [1574, 2008], [1560, 2008]]);
            change["edges"] = new[] { new Dictionary<string, object?> { ["segment"] = 1, ["slopeDegrees"] = 0 } };
            change["confirm"] = true;
            JsonElement roofEdit = await CallSuccessAsync(client, "edit_sketch", change);
            long edited = Track(roofEdit.GetProperty("data").GetProperty("data"), roof, cleanup);
            (await LoopsAsync(client, edited)).SelectMany(l => l).Should().Contain(c => !c.GetProperty("definesSlope").GetBoolean());

            await UndoAsync(client, roofEdit);

            // When Revit does not edit the sketch in place the roof was made again: undo makes the old one again, with a new id.
            long restoredId = edited == roof ? roof : (await RoofIdsAsync(client)).Except(roofsBefore).Single();
            cleanup.Add(restoredId);
            JsonElement[][] restored = await LoopsAsync(client, restoredId);
            Same(restored, roofBefore);
            restored.SelectMany(l => l).Should().OnlyContain(c => c.GetProperty("definesSlope").GetBoolean() && Math.Abs(c.GetProperty("slopeDegrees").GetDouble() - 30) < SlopeTolerance, "the slopes came back with the loops");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    // The roof to follow after an edit: when Revit could not edit the sketch in place the result names the roof that replaced the old one.
    private static long Track(JsonElement result, long roof, List<long> cleanup)
    {
        if (result.TryGetProperty("replaced", out JsonElement replaced) && replaced.ValueKind == JsonValueKind.Object)
        {
            long replacement = replaced.GetProperty("new").GetInt64();
            _ = cleanup.Remove(roof);
            cleanup.Add(replacement);
            return replacement;
        }

        return roof;
    }

    private static async Task<long[]> RoofIdsAsync(McpClient client)
    {
        JsonElement roofs = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Roofs" }, ["fields"] = Array.Empty<string>(), ["limit"] = 200 });
        return [.. roofs.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64())];
    }

    private sealed record Scene(long Level, double Elevation, long WallType);

    private static async Task<Scene> SetUpAsync(McpClient client)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Walls", ["limit"] = 1 });
        JsonElement[] items = [.. types.GetProperty("data").GetProperty("items").EnumerateArray()];
        Assert.SkipUnless(items.Length > 0, "Requires BIMproxy-Test-School.rvt (a wall type).");
        (long level, double elevation) = await LowestLevelWithElevationAsync(client);
        return new Scene(level, elevation, items[0].GetProperty("element").GetProperty("id").GetInt64());
    }

    private static async Task<long> LowestLevelAsync(McpClient client) => (await LowestLevelWithElevationAsync(client)).Level;

    // The lowest level of the model: the school has two, found by elevation.
    private static async Task<(long Level, double Elevation)> LowestLevelWithElevationAsync(McpClient client)
    {
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        (long id, double elevation) = levels.Values.OrderBy(l => l.Elevation).First();
        JsonElement floorTypes = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Floors", ["limit"] = 1 });
        Assert.SkipUnless(floorTypes.GetProperty("data").GetProperty("items").GetArrayLength() > 0, "Requires BIMproxy-Test-School.rvt (a floor type).");
        return (id, elevation);
    }

    private static async Task<List<long>> CreateRoomWallsAsync(McpClient client, Scene scene, double[][] points, List<long> cleanup)
    {
        List<long> ids = await VerificationSupport.CreateWallsAsync(client, scene.WallType, scene.Level, points, height: 2.5, closed: true);
        cleanup.AddRange(ids);
        ids.Should().HaveCount(4);
        return ids;
    }

    private static async Task<long> CreateFloorAsync(McpClient client, long level, double[][] outline, List<long> cleanup)
    {
        JsonElement response = await CallSuccessAsync(
            client,
            "create_floor",
            new Dictionary<string, object?> { ["levelId"] = level, ["outline"] = outline, ["idempotencyKey"] = NewKey("floor") });
        long id = response.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();
        cleanup.Add(id);
        return id;
    }

    // A hip roof of 30 degrees on every edge, 3 m above the level.
    private static async Task<long> CreateHipRoofAsync(McpClient client, long level, double[][] outline, List<long> cleanup)
    {
        JsonElement response = await CallSuccessAsync(
            client,
            "create_roof",
            new Dictionary<string, object?> { ["levelId"] = level, ["outline"] = outline, ["slopeDegrees"] = 30, ["offset"] = 3.0, ["idempotencyKey"] = NewKey("roof") });
        long id = response.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();
        cleanup.Add(id);
        return id;
    }

    private static Dictionary<string, object?> Edit(long id, double[][] outline) =>
        new() { ["id"] = id, ["outline"] = outline, ["idempotencyKey"] = NewKey("edit") };

    private static Dictionary<string, object?> With(Dictionary<string, object?> arguments, string name, object? value)
    {
        arguments[name] = value;
        return arguments;
    }

    private static async Task UndoAsync(McpClient client, JsonElement write)
    {
        string callId = write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
    }

    // Area as Revit computes it, read from a second query of the element.
    private static async Task<double> AreaAsync(McpClient client, long id)
    {
        JsonElement parameters = await CallSuccessAsync(client, "get_parameters", new Dictionary<string, object?> { ["id"] = id, ["parameters"] = new[] { "HOST_AREA_COMPUTED" } });
        return parameters.GetProperty("data").GetProperty("items").EnumerateArray().Single().GetProperty("value").GetDouble();
    }

    private static async Task<long> CountAsync(McpClient client, string category)
    {
        JsonElement found = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { category }, ["limit"] = 1, ["fields"] = Array.Empty<string>() });
        return found.GetProperty("data").GetProperty("totalCount").GetInt64();
    }

    // The loops of the sketch, outer first.
    private static async Task<JsonElement[][]> LoopsAsync(McpClient client, long id)
    {
        JsonElement sketch = await CallSuccessAsync(client, "get_sketch", new Dictionary<string, object?> { ["ids"] = new[] { id } });
        return [.. sketch.GetProperty("data").GetProperty("elements")[0].GetProperty("loops").EnumerateArray().Select(l => l.EnumerateArray().ToArray())];
    }

    // Two reads of a sketch hold the same curves: the same ends, to the millimetre, whatever the order Revit gives them.
    private static void Same(JsonElement[][] actual, JsonElement[][] expected)
    {
        actual.Should().HaveSameCount(expected);
        for (int l = 0; l < expected.Length; l++)
        {
            string[] a = [.. actual[l].Select(Signature).Order(StringComparer.Ordinal)];
            string[] e = [.. expected[l].Select(Signature).Order(StringComparer.Ordinal)];
            a.Should().Equal(e, "loop " + l);
        }
    }

    private static string Signature(JsonElement curve)
    {
        string[] ends = [Point(curve.GetProperty("start")), Point(curve.GetProperty("end"))];
        Array.Sort(ends, StringComparer.Ordinal);
        bool defines = curve.TryGetProperty("definesSlope", out JsonElement d) && d.GetBoolean();
        string slope = defines && curve.TryGetProperty("slopeDegrees", out JsonElement s) ? Invariant(Math.Round(s.GetDouble(), 1)) : "-";
        return curve.GetProperty("kind").GetString() + ":" + ends[0] + ":" + ends[1] + ":" + slope;
    }

    private static string Point(JsonElement point) =>
        Invariant(Math.Round(point[0].GetDouble(), 3)) + "," + Invariant(Math.Round(point[1].GetDouble(), 3)) + "," + Invariant(Math.Round(point[2].GetDouble(), 3));

    private static (double X, double Y) Xy(JsonElement point) => (Math.Round(point[0].GetDouble(), 3), Math.Round(point[1].GetDouble(), 3));

    private static void AssertNoWarnings(JsonElement response)
    {
        if (response.TryGetProperty("warnings", out JsonElement warnings))
        {
            // modelVersion is left out by these calls on purpose.
            warnings.EnumerateArray().Where(w => w.GetProperty("code").GetString() is not ("model_version_not_checked" or "element_replaced")).Should().BeEmpty("the edit raises no warning and drops nothing: " + warnings.GetRawText());
        }
    }
}
