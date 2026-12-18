// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: <c>get_curtain_grid</c> and <c>manage_curtain_wall</c> on <c>BIMproxy-Test-School.rvt</c>. The walls are drawn
/// 200 m or more north of the school and removed at the end. Types are found by the names the school generator gives them
/// and by category, panels and mullions by id: nothing depends on the language of Revit.
/// </summary>
public sealed class CurtainWallsInRevitTests
{
    private const string CurtainWallType = "SC Curtain Wall";
    private const string MetalMullion = "SC Mullion Metal";
    private const string SlatMullion = "SC Mullion Slat";
    private const string GlazedPanel = "SC Panel Glazed";
    private const string EmptyPanel = "SC Panel Empty";
    private const double Tolerance = 0.002;

    [Fact]
    public async Task A_wall_with_a_type_grid_is_read_with_its_layout_lines_panels_and_mullions()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup, extra: new() { ["verticalGridSpacing"] = 1.5, ["mullionTypeId"] = scene.Metal });

            JsonElement grid = await GridAsync(client, wall);

            grid.GetProperty("vertical").GetProperty("layout").GetString().Should().Be("fixed_distance");
            grid.GetProperty("vertical").GetProperty("value").GetDouble().Should().BeApproximately(1.5, Tolerance);
            grid.GetProperty("horizontal").GetProperty("layout").GetString().Should().Be("none");
            grid.GetProperty("length").GetDouble().Should().BeApproximately(6, Tolerance);
            // Revit measures the first line from the inner edge of the border mullion: half its width (at most 5 cm) past 1.5 m.
            double[] positions = [.. Lines(grid, "vertical").Select(l => l.GetProperty("position").GetDouble()).Order()];
            positions.Should().HaveCount(3);
            positions[0].Should().BeInRange(1.5 - Tolerance, 1.55);
            (positions[1] - positions[0]).Should().BeApproximately(1.5, Tolerance);
            (positions[2] - positions[1]).Should().BeApproximately(1.5, Tolerance);
            grid.GetProperty("panelCount").GetInt32().Should().Be(4);
            JsonElement[] panels = grid.GetProperty("panels").EnumerateArray().ToArray();
            panels.Select(p => p.GetProperty("column").GetInt32()).Should().Equal(0, 1, 2, 3);
            panels.Should().OnlyContain(p => p.GetProperty("row").GetInt32() == 0 && !p.GetProperty("pinned").GetBoolean());
            JsonElement[] mullions = grid.GetProperty("mullions").EnumerateArray().ToArray();
            mullions.Should().OnlyContain(m => m.GetProperty("typeId").GetInt64() == scene.Metal);
            mullions.Count(m => m.TryGetProperty("lineId", out _)).Should().Be(3, "one mullion per interior line; the borders have no line");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task The_panels_are_paged_across_the_walls_and_a_wall_that_is_not_curtain_is_named()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long first = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup, extra: new() { ["verticalGridSpacing"] = 1.5 });
            long second = await CreateWallAsync(client, scene, [[200, 310], [206, 310]], cleanup, extra: new() { ["verticalGridSpacing"] = 2.0 });
            long basic = await CreateWallAsync(client, scene, [[200, 320], [206, 320]], cleanup, typeId: scene.BasicWall);

            JsonElement page1 = (await CallSuccessAsync(client, "get_curtain_grid", new() { ["ids"] = new[] { first, second, basic, 999_999_999L }, ["limit"] = 5 })).GetProperty("data");

            page1.GetProperty("totalPanels").GetInt32().Should().Be(7);
            JsonElement[] walls = page1.GetProperty("walls").EnumerateArray().ToArray();
            walls.Select(w => w.GetProperty("panels").GetArrayLength()).Should().Equal(4, 1);
            page1.GetProperty("notCurtain").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(basic);
            page1.GetProperty("notFound").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(999_999_999L);
            string cursor = page1.GetProperty("nextCursor").GetString()!;

            JsonElement page2 = (await CallSuccessAsync(client, "get_curtain_grid", new() { ["ids"] = new[] { first, second, basic, 999_999_999L }, ["limit"] = 5, ["cursor"] = cursor })).GetProperty("data");

            page2.GetProperty("walls").EnumerateArray().Select(w => w.GetProperty("panels").GetArrayLength()).Should().Equal(0, 2);
            page2.TryGetProperty("nextCursor", out _).Should().BeFalse("the last page has no cursor");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task The_three_layouts_give_the_expected_lines_on_a_copy_of_the_type_and_a_shared_type_is_never_edited()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup);
            long witness = await CreateWallAsync(client, scene, [[200, 310], [206, 310]], cleanup);
            JsonElement before = await GridAsync(client, wall);

            JsonElement distance = await ManageAsync(client, wall, Layout("vertical", "fixed_distance", 0.15));
            cleanup.AddRange(Created(distance));
            JsonElement grid = GridOf(distance);
            distance.GetProperty("data").GetProperty("data").GetProperty("typeChanged").GetBoolean().Should().BeTrue();
            grid.GetProperty("wallTypeId").GetInt64().Should().NotBe(before.GetProperty("wallTypeId").GetInt64());
            Lines(grid, "vertical").Should().HaveCount(39, "0.15 m over 6 m: 40 divisions, no line on the borders");
            grid.GetProperty("panelCount").GetInt32().Should().Be(40);

            // The same layout again: nothing to change, nothing new.
            JsonElement again = await ManageAsync(client, wall, Layout("vertical", "fixed_distance", 0.15));
            again.GetProperty("data").GetProperty("data").GetProperty("typeChanged").GetBoolean().Should().BeFalse();

            // The 0.15 m layout made 40 panels and 39 lines: replacing them is a large deletion that the user confirms.
            JsonElement number = await ManageConfirmedAsync(client, wall, Layout("vertical", "fixed_number", 6), Layout("horizontal", "fixed_number", 2));
            cleanup.AddRange(Created(number));
            Lines(GridOf(number), "vertical").Should().HaveCount(5);
            Lines(GridOf(number), "horizontal").Should().HaveCount(1);
            GridOf(number).GetProperty("panelCount").GetInt32().Should().Be(12);
            GridOf(number).GetProperty("vertical").GetProperty("layout").GetString().Should().Be("fixed_number");
            GridOf(number).GetProperty("vertical").GetProperty("value").GetDouble().Should().Be(6);

            JsonElement maximum = await ManageConfirmedAsync(client, wall, Layout("vertical", "maximum_spacing", 1.5), Layout("horizontal", "none"));
            cleanup.AddRange(Created(maximum));
            Lines(GridOf(maximum), "vertical").Should().HaveCount(3, "4 equal divisions of at most 1.5 m");
            // Revit keeps the line that the earlier fixed number made when the layout goes back to none: the layout is what is asked.
            GridOf(maximum).GetProperty("horizontal").GetProperty("layout").GetString().Should().Be("none");

            // The wall that shares the source type still has the layout it had.
            JsonElement other = await GridAsync(client, witness);
            other.GetProperty("wallTypeId").GetInt64().Should().Be(before.GetProperty("wallTypeId").GetInt64());
            other.GetProperty("vertical").GetProperty("layout").GetString().Should().Be(before.GetProperty("vertical").GetProperty("layout").GetString());
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Lines_are_added_and_removed_on_a_straight_wall_and_the_wrong_positions_are_refused_in_the_plan()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup);

            JsonElement added = await ManageAsync(client, wall, AddLines("vertical", 1.0, 2.5), AddLines("horizontal", 2.1));
            JsonElement[] outcomes = added.GetProperty("data").GetProperty("data").GetProperty("operations").EnumerateArray().ToArray();
            outcomes[0].GetProperty("lineIds").GetArrayLength().Should().Be(2);
            outcomes[1].GetProperty("lineIds").GetArrayLength().Should().Be(1);
            JsonElement grid = GridOf(added);
            AssertPositions(grid, "vertical", 1.0, 2.5);
            Lines(grid, "horizontal").Single().GetProperty("position").GetDouble().Should().BeApproximately(2.1, Tolerance);
            grid.GetProperty("panelCount").GetInt32().Should().Be(6);

            long vertical = outcomes[0].GetProperty("lineIds")[0].GetInt64();
            JsonElement removed = await ManageAsync(client, wall, new Dictionary<string, object?> { ["op"] = "remove_grid_lines", ["lineIds"] = new[] { vertical } });
            Lines(GridOf(removed), "vertical").Should().HaveCount(1);
            removed.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue(removed.GetRawText());

            string onLine = await RefusedAsync(client, wall, AddLines("vertical", 3.0), AddLines("vertical", 2.5004));
            onLine.Should().Contain("Operation 1").And.Contain("invalid_arguments").And.Contain("existing grid line");
            string outside = await RefusedAsync(client, wall, AddLines("vertical", 6.5));
            outside.Should().Contain("Operation 0").And.Contain("not inside the wall");
            (await GridAsync(client, wall)).GetProperty("lines").GetArrayLength().Should().Be(2, "a refused request changes nothing");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Lines_are_placed_along_the_arc_of_an_arc_wall()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            // A half circle of radius 5: 15.708 m along the arc.
            long wall = await CreateWallAsync(client, scene, [[200, 400], [210, 400]], cleanup, arcs: [new() { ["segment"] = 1, ["through"] = new[] { 205.0, 405.0 } }]);

            JsonElement response = await ManageAsync(client, wall, AddLines("vertical", 4.0, 10.0), AddLines("horizontal", 1.5));

            JsonElement grid = GridOf(response);
            grid.GetProperty("length").GetDouble().Should().BeApproximately(5 * Math.PI, Tolerance);
            AssertPositions(grid, "vertical", 4.0, 10.0);
            grid.GetProperty("panelCount").GetInt32().Should().Be(6);
            grid.GetProperty("panels").EnumerateArray().Max(p => p.GetProperty("column").GetInt32()).Should().Be(2);

            string beyond = await RefusedAsync(client, wall, AddLines("vertical", 16.0));
            beyond.Should().Contain("not inside the wall");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Panels_are_set_by_id_and_all_and_a_pinned_panel_is_unpinned_and_counted()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup, extra: new() { ["verticalGridSpacing"] = 1.5 });
            JsonElement[] panels = (await GridAsync(client, wall)).GetProperty("panels").EnumerateArray().ToArray();
            // Revit does not let the API pin a curtain panel ("Element cannot be pinned or unpinned"): nothing to unpin here.
            long pinned = panels[1].GetProperty("id").GetInt64();

            JsonElement one = await ManageAsync(client, wall, new Dictionary<string, object?> { ["op"] = "set_panels", ["panelIds"] = new[] { panels[0].GetProperty("id").GetInt64(), pinned }, ["typeId"] = scene.EmptyPanel });

            JsonElement result = one.GetProperty("data").GetProperty("data");
            result.GetProperty("unpinned").GetInt32().Should().Be(0);
            result.GetProperty("operations")[0].GetProperty("count").GetInt32().Should().Be(2);
            JsonElement[] after = GridOf(one).GetProperty("panels").EnumerateArray().ToArray();
            after.Select(p => p.GetProperty("typeId").GetInt64()).Should().Equal(scene.EmptyPanel, scene.EmptyPanel, after[2].GetProperty("typeId").GetInt64(), after[3].GetProperty("typeId").GetInt64());
            after.Should().OnlyContain(p => !p.GetProperty("pinned").GetBoolean());

            JsonElement all = await ManageAsync(client, wall, new Dictionary<string, object?> { ["op"] = "set_panels", ["all"] = true, ["typeId"] = scene.Glazed });
            GridOf(all).GetProperty("panels").EnumerateArray().Should().OnlyContain(p => p.GetProperty("typeId").GetInt64() == scene.Glazed);
            GridOf(all).GetProperty("panelTypes").EnumerateArray().Single().GetProperty("count").GetInt32().Should().Be(4);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Mullions_are_set_on_every_line_and_removed_on_one()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup);
            JsonElement lines = await ManageAsync(client, wall, AddLines("vertical", 1.5, 3.0, 4.5));
            long[] ids = Lines(GridOf(lines), "vertical").Select(l => l.GetProperty("id").GetInt64()).ToArray();
            ids.Should().HaveCount(3);

            JsonElement set = await ManageAsync(client, wall, new Dictionary<string, object?> { ["op"] = "set_mullions", ["all"] = true, ["typeId"] = scene.Metal });
            cleanup.AddRange(Created(set));
            JsonElement[] mullions = GridOf(set).GetProperty("mullions").EnumerateArray().Where(m => m.TryGetProperty("lineId", out _)).ToArray();
            mullions.Select(m => m.GetProperty("lineId").GetInt64()).Distinct().Should().BeEquivalentTo(ids);
            mullions.Should().OnlyContain(m => m.GetProperty("typeId").GetInt64() == scene.Metal);

            // A second type on the same lines changes the mullions that exist instead of adding new ones.
            JsonElement slat = await ManageAsync(client, wall, new Dictionary<string, object?> { ["op"] = "set_mullions", ["lineIds"] = new[] { ids[0] }, ["typeId"] = scene.Slat });
            GridOf(slat).GetProperty("mullionCount").GetInt32().Should().Be(GridOf(set).GetProperty("mullionCount").GetInt32());
            GridOf(slat).GetProperty("mullions").EnumerateArray().Where(m => LineOf(m) == ids[0])
                .Should().OnlyContain(m => m.GetProperty("typeId").GetInt64() == scene.Slat);

            JsonElement removed = await ManageAsync(client, wall, new Dictionary<string, object?> { ["op"] = "remove_mullions", ["lineIds"] = new[] { ids[1] } });
            JsonElement[] left = GridOf(removed).GetProperty("mullions").EnumerateArray().ToArray();
            left.Select(LineOf).Should().NotContain(ids[1]);
            left.Select(LineOf).Should().Contain(ids[2]);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task The_slats_of_the_school_model_are_one_mullion_per_line_at_the_fact_spacing()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            // Facts of the school model: a 16 m wall, slats every 0.2 m, 79 interior lines, 81 mullions.
            long wall = await CreateWallAsync(client, scene, [[200, 500], [216, 500]], cleanup);

            JsonElement response = await ManageAsync(
                client,
                wall,
                Layout("vertical", "fixed_distance", 0.2),
                new Dictionary<string, object?> { ["op"] = "set_panels", ["all"] = true, ["typeId"] = scene.EmptyPanel },
                new Dictionary<string, object?> { ["op"] = "set_mullions", ["all"] = true, ["typeId"] = scene.Slat });
            cleanup.AddRange(Created(response));

            JsonElement grid = GridOf(response);
            // Revit starts the slats half a mullion before the first multiple of 0.2 m: 80 lines on 16 m, 0.2 m apart.
            double[] slats = [.. Lines(grid, "vertical").Select(l => l.GetProperty("position").GetDouble()).Order()];
            slats.Length.Should().BeInRange(79, 80);
            slats.Zip(slats.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => Math.Abs(gap - 0.2) < Tolerance);
            grid.GetProperty("panelTypes").EnumerateArray().Single().GetProperty("typeId").GetInt64().Should().Be(scene.EmptyPanel);
            grid.GetProperty("mullionTypes").EnumerateArray().Single().GetProperty("typeId").GetInt64().Should().Be(scene.Slat);
            grid.GetProperty("mullionCount").GetInt32().Should().BeGreaterThanOrEqualTo(79);
            grid.GetProperty("panelCount").GetInt32().Should().BeInRange(80, 81, "one panel more than lines");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_request_that_cannot_be_done_is_refused_with_the_index_of_its_operation_and_changes_nothing()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup);
            long basic = await CreateWallAsync(client, scene, [[200, 320], [206, 320]], cleanup, typeId: scene.BasicWall);

            (await RefusedAsync(client, basic, AddLines("vertical", 1.0))).Should().Contain("not a curtain wall");
            (await RefusedAsync(client, wall, AddLines("vertical", 1.0), new Dictionary<string, object?> { ["op"] = "remove_grid_lines", ["lineIds"] = new[] { 1L } })).Should().Contain("Operation 1");
            (await RefusedAsync(client, wall, new Dictionary<string, object?> { ["op"] = "set_panels", ["all"] = true, ["typeId"] = scene.Metal })).Should().Contain("not a panel type");
            (await RefusedAsync(client, wall, new Dictionary<string, object?> { ["op"] = "set_mullions", ["all"] = true, ["typeId"] = scene.Glazed })).Should().Contain("not a mullion type");
            (await RefusedAsync(client, wall, new Dictionary<string, object?> { ["op"] = "set_panels", ["panelIds"] = new[] { 1L }, ["all"] = true, ["typeId"] = scene.Glazed })).Should().Contain("either");
            (await RefusedAsync(client, wall, Layout("vertical", "fixed_distance", -1))).Should().Contain("spacing");
            (await RefusedAsync(client, wall, new Dictionary<string, object?> { ["op"] = "remove_mullions", ["all"] = true })).Should().Contain("no grid line");
            (await GridAsync(client, wall)).GetProperty("lines").GetArrayLength().Should().Be(0);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_dry_run_reports_the_grid_and_leaves_the_wall_as_it_was()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup);
            JsonElement before = await GridAsync(client, wall);

            JsonElement preview = await ManageAsync(client, wall, true, Layout("vertical", "fixed_distance", 1.0), AddLines("horizontal", 1.0));

            preview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            Lines(GridOf(preview), "vertical").Should().HaveCount(5);
            JsonElement after = await GridAsync(client, wall);
            after.GetProperty("wallTypeId").GetInt64().Should().Be(before.GetProperty("wallTypeId").GetInt64());
            after.GetProperty("lines").GetArrayLength().Should().Be(0);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task One_undo_brings_back_the_type_the_lines_and_the_panels()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup);
            JsonElement before = await GridAsync(client, wall);

            JsonElement write = await ManageAsync(
                client,
                wall,
                Layout("vertical", "fixed_number", 3),
                AddLines("horizontal", 1.0),
                new Dictionary<string, object?> { ["op"] = "set_panels", ["all"] = true, ["typeId"] = scene.EmptyPanel });
            cleanup.AddRange(Created(write));
            write.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue(write.GetRawText());

            string callId = write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallSuccessAsync(client, "undo_action", new() { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
            cleanup.Clear();

            JsonElement after = await GridAsync(client, wall);
            after.GetProperty("wallTypeId").GetInt64().Should().Be(before.GetProperty("wallTypeId").GetInt64());
            after.GetProperty("lines").GetArrayLength().Should().Be(0);
            after.GetProperty("panelCount").GetInt32().Should().Be(before.GetProperty("panelCount").GetInt32());
            after.GetProperty("panelTypes").EnumerateArray().Select(t => t.GetProperty("typeId").GetInt64())
                .Should().Equal(before.GetProperty("panelTypes").EnumerateArray().Select(t => t.GetProperty("typeId").GetInt64()));
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Removing_lines_and_mullions_is_undone_to_the_same_grid()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = await CreateWallAsync(client, scene, [[200, 300], [206, 300]], cleanup);
            JsonElement built = await ManageAsync(
                client,
                wall,
                AddLines("vertical", 1.5, 3.0, 4.5),
                AddLines("horizontal", 1.2),
                new Dictionary<string, object?> { ["op"] = "set_mullions", ["all"] = true, ["typeId"] = scene.Metal },
                new Dictionary<string, object?> { ["op"] = "set_panels", ["all"] = true, ["typeId"] = scene.EmptyPanel });
            cleanup.AddRange(Created(built));
            JsonElement before = await GridAsync(client, wall);
            long middle = Lines(before, "vertical")[1].GetProperty("id").GetInt64();

            // One line goes with its mullions; one undo draws it again with its mullions and the panel types of the cells.
            JsonElement removed = await ManageAsync(client, wall, new Dictionary<string, object?> { ["op"] = "remove_grid_lines", ["lineIds"] = new[] { middle } });
            (await GridAsync(client, wall)).GetProperty("lines").GetArrayLength().Should().Be(before.GetProperty("lines").GetArrayLength() - 1);
            await UndoAsync(client, removed);
            AssertSameGrid(before, await GridAsync(client, wall));

            // Removing the mullions of a line is undone the same way.
            long first = Lines(before, "vertical")[0].GetProperty("id").GetInt64();
            JsonElement stripped = await ManageAsync(client, wall, new Dictionary<string, object?> { ["op"] = "remove_mullions", ["lineIds"] = new[] { first } });
            (await GridAsync(client, wall)).GetProperty("mullionCount").GetInt32().Should().BeLessThan(before.GetProperty("mullionCount").GetInt32());
            await UndoAsync(client, stripped);
            AssertSameGrid(before, await GridAsync(client, wall));
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    private static async Task UndoAsync(McpClient client, JsonElement write)
    {
        write.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue(write.GetRawText());
        string callId = write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
        _ = await CallSuccessAsync(client, "undo_action", new() { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
    }

    // Ids change when a line is drawn again: the grid is the same by positions, mullion and panel types per cell.
    private static void AssertSameGrid(JsonElement expected, JsonElement actual)
    {
        foreach (string direction in new[] { "vertical", "horizontal" })
        {
            double[] a = [.. Lines(expected, direction).Select(l => l.GetProperty("position").GetDouble()).Order()];
            double[] b = [.. Lines(actual, direction).Select(l => l.GetProperty("position").GetDouble()).Order()];
            b.Should().HaveCount(a.Length);
            for (int i = 0; i < a.Length; i++)
            {
                b[i].Should().BeApproximately(a[i], Tolerance);
            }
        }

        actual.GetProperty("panelCount").GetInt32().Should().Be(expected.GetProperty("panelCount").GetInt32());
        actual.GetProperty("mullionCount").GetInt32().Should().Be(expected.GetProperty("mullionCount").GetInt32());
        string[] Cells(JsonElement grid) => [.. grid.GetProperty("panels").EnumerateArray().OrderBy(p => p.GetProperty("row").GetInt32()).ThenBy(p => p.GetProperty("column").GetInt32())
            .Select(p => p.GetProperty("row").GetInt32() + "," + p.GetProperty("column").GetInt32() + ":" + p.GetProperty("typeId").GetInt64())];
        Cells(actual).Should().Equal(Cells(expected));
        string[] Types(JsonElement grid) => [.. grid.GetProperty("mullionTypes").EnumerateArray().Select(t => t.GetProperty("typeId").GetInt64() + "x" + t.GetProperty("count").GetInt32()).Order()];
        Types(actual).Should().Equal(Types(expected));
    }

    [Fact]
    public async Task A_canary_in_a_type_name_never_reaches_the_ai_in_either_tool()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        string? duplicateCall = null;
        await using var canaries = new CanaryScope(client, dev);
        try
        {
            await canaries.SetupAsync(null);
            JsonElement duplicate = await CallSuccessAsync(client, "manage_types", new() { ["operation"] = "duplicate", ["typeId"] = scene.Metal, ["newName"] = "Canary Tower mullion", ["idempotencyKey"] = NewKey("canary-type") });
            duplicateCall = duplicate.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString();
            long canaryType = Created(duplicate).Single();
            long wall = await CreateWallAsync(client, scene, [[200, 600], [206, 600]], cleanup);

            CallToolResult write = await client.CallToolRoutedAsync(
                "manage_curtain_wall",
                new Dictionary<string, object?> { ["id"] = wall, ["operations"] = new object[] { AddLines("vertical", 1.5), new Dictionary<string, object?> { ["op"] = "set_mullions", ["all"] = true, ["typeId"] = canaryType } }, ["idempotencyKey"] = NewKey("canary") },
                cancellationToken: TestContext.Current.CancellationToken);
            string writeText = write.Content.OfType<TextContentBlock>().Single().Text;
            write.IsError.Should().NotBe(true, writeText);
            AcceptanceSupport.AssertNoCanary(writeText, "manage_curtain_wall");
            writeText.Should().Contain("mullionTypes");

            CallToolResult read = await client.CallToolRoutedAsync("get_curtain_grid", new Dictionary<string, object?> { ["ids"] = new[] { wall } }, cancellationToken: TestContext.Current.CancellationToken);
            string readText = read.Content.OfType<TextContentBlock>().Single().Text;
            read.IsError.Should().NotBe(true, readText);
            AcceptanceSupport.AssertNoCanary(readText, "get_curtain_grid");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
            if (duplicateCall is not null)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = duplicateCall, ["idempotencyKey"] = NewKey("canary-undo") }, cancellationToken: TestContext.Current.CancellationToken);
            }
        }
    }

    private sealed record Scene(long Level, long Curtain, long BasicWall, long Metal, long Slat, long Glazed, long EmptyPanel);

    private static async Task<Scene> SetUpAsync(McpClient client)
    {
        Dictionary<string, long> walls = await TypesAsync(client, "OST_Walls");
        Dictionary<string, long> mullions = await TypesAsync(client, "OST_CurtainWallMullions");
        Dictionary<string, long> panels = await TypesAsync(client, "OST_CurtainWallPanels");
        Assert.SkipUnless(
            walls.ContainsKey(CurtainWallType) && mullions.ContainsKey(MetalMullion) && mullions.ContainsKey(SlatMullion) && panels.ContainsKey(GlazedPanel) && panels.ContainsKey(EmptyPanel),
            "Requires BIMproxy-Test-School.rvt (curtain wall, mullion and panel types).");
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        long basic = walls.Where(w => w.Key != CurtainWallType).Select(w => w.Value).First();
        return new Scene(levels.Values.OrderBy(l => l.Elevation).First().Id, walls[CurtainWallType], basic, mullions[MetalMullion], mullions[SlatMullion], panels[GlazedPanel], panels[EmptyPanel]);
    }

    private static async Task<Dictionary<string, long>> TypesAsync(McpClient client, string category)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new() { ["category"] = category, ["limit"] = 200 });
        Dictionary<string, long> byName = [];
        foreach (JsonElement item in types.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            _ = byName.TryAdd(item.GetProperty("name").GetString()!, item.GetProperty("element").GetProperty("id").GetInt64());
        }

        return byName;
    }

    private static async Task<long> CreateWallAsync(
        McpClient client,
        Scene scene,
        double[][] points,
        List<long> cleanup,
        Dictionary<string, object?>[]? arcs = null,
        long? typeId = null,
        Dictionary<string, object?>? extra = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["points"] = points,
            ["typeId"] = typeId ?? scene.Curtain,
            ["baseLevelId"] = scene.Level,
            ["height"] = 3.0,
            ["idempotencyKey"] = NewKey("curtain"),
        };
        if (arcs is not null)
        {
            arguments["arcs"] = arcs;
        }

        foreach (KeyValuePair<string, object?> pair in extra ?? [])
        {
            arguments[pair.Key] = pair.Value;
        }

        JsonElement response = await CallSuccessAsync(client, "create_wall", arguments);
        cleanup.AddRange(Created(response));
        return response.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<JsonElement> GridAsync(McpClient client, long wall) =>
        (await CallSuccessAsync(client, "get_curtain_grid", new() { ["ids"] = new[] { wall }, ["limit"] = 500 })).GetProperty("data").GetProperty("walls")[0];

    private static JsonElement GridOf(JsonElement write) => write.GetProperty("data").GetProperty("data").GetProperty("grid");

    private static JsonElement[] Lines(JsonElement grid, string direction) =>
        [.. grid.GetProperty("lines").EnumerateArray().Where(l => l.GetProperty("direction").GetString() == direction)];

    private static long? LineOf(JsonElement mullion) => mullion.TryGetProperty("lineId", out JsonElement line) ? line.GetInt64() : null;

    private static void AssertPositions(JsonElement grid, string direction, params double[] expected)
    {
        double[] actual = [.. Lines(grid, direction).Select(l => l.GetProperty("position").GetDouble()).Order()];
        actual.Should().HaveCount(expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            actual[i].Should().BeApproximately(expected[i], Tolerance, direction + " line " + i);
        }
    }

    // A layout that replaces many lines and panels is a large deletion: the user confirms it.
    private static Task<JsonElement> ManageConfirmedAsync(McpClient client, long wall, params Dictionary<string, object?>[] operations) =>
        CallSuccessAsync(client, "manage_curtain_wall", new() { ["id"] = wall, ["operations"] = operations, ["dryRun"] = false, ["confirm"] = true, ["idempotencyKey"] = NewKey("manage") });

    private static Task<JsonElement> ManageAsync(McpClient client, long wall, params Dictionary<string, object?>[] operations) =>
        ManageAsync(client, wall, false, operations);

    private static Task<JsonElement> ManageAsync(McpClient client, long wall, bool dryRun, params Dictionary<string, object?>[] operations) =>
        CallSuccessAsync(client, "manage_curtain_wall", new() { ["id"] = wall, ["operations"] = operations, ["dryRun"] = dryRun, ["idempotencyKey"] = NewKey("manage") });

    private static async Task<string> RefusedAsync(McpClient client, long wall, params Dictionary<string, object?>[] operations)
    {
        await RearmCircuitBreakerAsync();
        CallToolResult result = await client.CallToolRoutedAsync(
            "manage_curtain_wall",
            new Dictionary<string, object?> { ["id"] = wall, ["operations"] = operations, ["idempotencyKey"] = NewKey("refused") },
            cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().BeTrue("the request must be refused: " + text);
        return text;
    }

    private static Dictionary<string, object?> Layout(string direction, string layout, double? value = null)
    {
        var operation = new Dictionary<string, object?> { ["op"] = "set_layout", ["direction"] = direction, ["layout"] = layout };
        if (value is not null)
        {
            operation["value"] = value;
        }

        return operation;
    }

    private static Dictionary<string, object?> AddLines(string direction, params double[] positions) =>
        new() { ["op"] = "add_grid_lines", ["direction"] = direction, ["positions"] = positions };
}
