// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: <c>modify_wall</c> on existing walls of <c>BIMproxy-Test-School.rvt</c>: the location line of straight and
/// arc walls (the body stays, or with <c>keepLocationCurve</c> the curve stays), attachments to a sloped roof and a floor,
/// detach one then all, a refused target, a curtain wall, dry run and undo. Everything is drawn far north of the school
/// and removed at the end. Types are the ones the school generator names, levels are found by elevation: nothing depends
/// on the language of Revit.
/// </summary>
public sealed class WallAttachInRevitTests
{
    private const string WallTypeName = "SC Wing Wall";
    private const string CurtainWallTypeName = "SC Curtain Wall";
    private const double OneMillimetre = 0.001;
    private const double Tolerance = 0.002;
    private static readonly double RoofTan = Math.Tan(30 * Math.PI / 180);

    [Fact]
    public async Task The_location_line_of_a_straight_wall_changes_and_the_body_stays_where_it_was()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, scene, [[900, 2000], [908, 2000]], cleanup)).Single();
            JsonElement before = await ProbeAsync(client, wall);
            JsonElement boxBefore = await BoxAsync(client, wall);
            double width = before.GetProperty("width").GetDouble();

            JsonElement response = await ModifyAsync(client, wall, ("locationLine", "finish_face_exterior"));

            JsonElement after = WallOf(response);
            after.GetProperty("locationLine").GetString().Should().Be("finish_face_exterior");
            BoxesShouldMatch(await BoxAsync(client, wall), boxBefore, OneMillimetre, "the body does not move");
            // Revit keeps the body centred on the location curve, so with the line changed alone neither moves.
            Math.Abs(CurveY(after) - CurveY(before)).Should().BeApproximately(0, OneMillimetre, "the curve is the centre of the body, which stays");
            NoValueNotApplied(response);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task With_keep_location_curve_the_line_drawn_stays_and_the_wall_moves_by_half_the_thickness()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, scene, [[900, 2010], [908, 2010]], cleanup)).Single();
            JsonElement before = await ProbeAsync(client, wall);
            JsonElement boxBefore = await BoxAsync(client, wall);
            double width = before.GetProperty("width").GetDouble();

            JsonElement response = await ModifyAsync(client, wall, ("locationLine", "finish_face_exterior"), ("keepLocationCurve", true));

            // The line drawn stays where it was: the wall (and its centre curve) moves by half the thickness.
            Math.Abs(CurveY(WallOf(response)) - CurveY(before)).Should().BeApproximately(width / 2, Tolerance, "the centre curve follows the body");
            double shift = Math.Abs(CentreY(await BoxAsync(client, wall)) - CentreY(boxBefore));
            shift.Should().BeApproximately(width / 2, Tolerance, "the body moved by half the thickness");
            NoValueNotApplied(response);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_location_line_of_an_arc_wall_keeps_its_radius_and_the_body_or_moves_both_with_keep_location_curve(bool keepLocationCurve)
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
                    ["points"] = new[] { new[] { 1000.0, 2000.0 }, new[] { 1010.0, 2000.0 } },
                    ["arcs"] = new[] { new Dictionary<string, object?> { ["segment"] = 1, ["through"] = new[] { 1005.0, 2005.0 } } },
                    ["typeId"] = scene.WallType,
                    ["baseLevelId"] = scene.Level,
                    ["height"] = 2.5,
                    ["idempotencyKey"] = NewKey("arc"),
                });
            cleanup.AddRange(Created(created));
            long wall = cleanup[0];
            JsonElement before = await ProbeAsync(client, wall);
            JsonElement boxBefore = await BoxAsync(client, wall);
            double width = before.GetProperty("width").GetDouble();

            JsonElement response = await ModifyAsync(client, wall, ("locationLine", "finish_face_interior"), ("keepLocationCurve", keepLocationCurve));

            JsonElement after = WallOf(response);
            after.GetProperty("locationCurve").GetProperty("kind").GetString().Should().Be("arc");
            double radiusBefore = before.GetProperty("radius").GetDouble();
            double radiusAfter = after.GetProperty("radius").GetDouble();
            if (keepLocationCurve)
            {
                Math.Abs(radiusAfter - radiusBefore).Should().BeApproximately(width / 2, Tolerance, "the line drawn stays: the arc of the centre moves with the body");
                BoxesDiffer(await BoxAsync(client, wall), boxBefore, width / 4).Should().BeTrue("the body moved");
            }
            else
            {
                radiusAfter.Should().BeApproximately(radiusBefore, OneMillimetre, "the arc is the centre of the body, which stays");
                BoxesShouldMatch(await BoxAsync(client, wall), boxBefore, OneMillimetre, "the body does not move");
            }

            NoValueNotApplied(response);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Four_walls_attached_to_a_sloped_roof_follow_it_and_detach_takes_one_then_all()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long[] walls = await CreateRoomAsync(client, scene, 1100, 2000, cleanup);
            long roof = await CreateRoofAsync(client, scene, 1100, 2000, cleanup);
            double flatTop = (await ProbeAsync(client, walls[0])).GetProperty("zMax").GetDouble();

            JsonElement attach = await ModifyAsync(client, walls, ("attachTop", new[] { roof }));

            JsonElement[] attached = WallsOf(attach);
            attached.Should().HaveCount(4);
            attached.Should().OnlyContain(w => w.GetProperty("attachedTop").EnumerateArray().Select(e => e.GetInt64()).SequenceEqual(new[] { roof }));
            attached.Should().OnlyContain(w => w.GetProperty("zMax").GetDouble() > flatTop + 0.3, "the walls rise to the roof");
            double[] tops = attached.Select(w => w.GetProperty("zMax").GetDouble()).ToArray();
            tops.Distinct().Count().Should().BeGreaterThan(1, "the roof is sloped, the walls differ");
            // The east wall stands 4 m from its eave, the three others 2 m from theirs.
            JsonElement east = attached.Single(w => w.GetProperty("element").GetProperty("id").GetInt64() == walls[0]);
            double others = attached.Where(w => w.GetProperty("element").GetProperty("id").GetInt64() != walls[0]).Max(w => w.GetProperty("zMax").GetDouble());
            (east.GetProperty("zMax").GetDouble() - others).Should().BeApproximately(2 * RoofTan, 0.05, "zMax follows the slope of the roof");
            NoValueNotApplied(attach);

            JsonElement detachOne = await ModifyAsync(client, new[] { walls[1] }, ("detach", new[] { roof }));
            WallOf(detachOne).TryGetProperty("attachedTop", out _).Should().BeFalse("the wall is detached");
            WallOf(detachOne).GetProperty("zMax").GetDouble().Should().BeApproximately(flatTop, Tolerance, "a detached wall goes back to its own top");

            JsonElement detachAll = await ModifyAsync(client, walls, ("detach", "all"));
            WallsOf(detachAll).Should().OnlyContain(w => !Has(w, "attachedTop") && !Has(w, "attachedBase"));
            WallsOf(detachAll).Should().OnlyContain(w => Math.Abs(w.GetProperty("zMax").GetDouble() - flatTop) < Tolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_wall_base_attached_to_a_floor_below_goes_down_to_it()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, scene, [[1200, 2000], [1208, 2000]], cleanup)).Single();
            JsonElement floor = await CallSuccessAsync(
                client,
                "create_floor",
                new Dictionary<string, object?>
                {
                    ["outline"] = new[] { new[] { 1198.0, 1998.0 }, new[] { 1210.0, 1998.0 }, new[] { 1210.0, 2004.0 }, new[] { 1198.0, 2004.0 } },
                    ["levelId"] = scene.Level,
                    ["offset"] = -0.3,
                    ["idempotencyKey"] = NewKey("floor"),
                });
            long floorId = floor.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();
            cleanup.Add(floorId);
            double zMinBefore = ZOf(await BoxAsync(client, wall), "min");

            JsonElement response = await ModifyAsync(client, wall, ("attachBase", new[] { floorId }));

            WallOf(response).GetProperty("attachedBase").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(floorId);
            ZOf(await BoxAsync(client, wall), "min").Should().BeLessThan(zMinBefore - 0.2, "the base went down to the floor");
            NoValueNotApplied(response);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_target_revit_does_not_accept_is_refused_by_its_id_and_nothing_changes()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, scene, [[1300, 2000], [1308, 2000]], cleanup)).Single();
            JsonElement boxBefore = await BoxAsync(client, wall);

            foreach (long invalid in new[] { scene.Level, wall, 9_999_999_999L })
            {
                (bool isError, JsonElement error) = await CallRawAsync(client, "modify_wall", Arguments(new[] { wall }, ("attachTop", new[] { invalid })));

                isError.Should().BeTrue("id " + invalid);
                JsonElement failure = error.GetProperty("error");
                failure.GetProperty("code").GetString().Should().Be("invalid_arguments");
                failure.GetProperty("details").GetProperty("refusedIds").GetString().Should().Be(invalid.ToString(System.Globalization.CultureInfo.InvariantCulture));
                failure.GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace();
            }

            BoxesShouldMatch(await BoxAsync(client, wall), boxBefore, OneMillimetre, "a refusal changes nothing");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_curtain_wall_is_flipped_and_attached_to_a_roof_but_its_type_stays_refused()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        Assert.SkipUnless(scene.CurtainWallType is not null, "Requires the curtain wall type of BIMproxy-Test-School.rvt.");
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, scene, [[1400, 2000], [1406, 2000]], cleanup, typeId: scene.CurtainWallType, height: 2.5)).Single();
            long roof = await CreateRoofAsync(client, scene, 1400, 2000, cleanup);
            JsonElement before = await ProbeAsync(client, wall);

            JsonElement response = await ModifyAsync(client, new[] { wall }, ("flip", true), ("attachTop", new[] { roof }));

            JsonElement after = WallOf(response);
            after.GetProperty("flipped").GetBoolean().Should().Be(!before.GetProperty("flipped").GetBoolean());
            after.GetProperty("attachedTop").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(roof);
            after.GetProperty("zMax").GetDouble().Should().BeGreaterThan(before.GetProperty("zMax").GetDouble() + 0.3);

            JsonElement detached = await ModifyAsync(client, wall, ("detach", "all"));
            WallOf(detached).TryGetProperty("attachedTop", out _).Should().BeFalse();

            (bool isError, JsonElement error) = await CallRawAsync(client, "modify_wall", Arguments(new[] { wall }, ("typeId", scene.WallType)));
            isError.Should().BeTrue("the type of a curtain wall stays refused");
            error.GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_arguments");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_dry_run_shows_the_attachment_and_leaves_the_wall_as_it_was()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, scene, [[1500, 2000], [1508, 2000]], cleanup)).Single();
            long roof = await CreateRoofAsync(client, scene, 1500, 2000, cleanup);
            JsonElement boxBefore = await BoxAsync(client, wall);

            JsonElement preview = await ModifyAsync(client, wall, ("attachTop", new[] { roof }), ("dryRun", true));

            preview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            WallOf(preview).GetProperty("attachedTop").GetArrayLength().Should().Be(1);
            BoxesShouldMatch(await BoxAsync(client, wall), boxBefore, OneMillimetre, "a dry run is rolled back");
            (await ProbeAsync(client, wall)).TryGetProperty("attachedTop", out _).Should().BeFalse();
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task One_undo_restores_the_location_line_the_curve_and_the_attachments()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, scene, [[1600, 2000], [1608, 2000]], cleanup)).Single();
            long roof = await CreateRoofAsync(client, scene, 1600, 2000, cleanup);
            JsonElement before = await ProbeAsync(client, wall);
            JsonElement boxBefore = await BoxAsync(client, wall);

            JsonElement line = await ModifyAsync(client, wall, ("locationLine", "core_exterior"));
            await UndoAsync(client, line);
            JsonElement afterLine = await ProbeAsync(client, wall);
            afterLine.GetProperty("locationLine").GetString().Should().Be(before.GetProperty("locationLine").GetString());
            CurveY(afterLine).Should().BeApproximately(CurveY(before), OneMillimetre, "the curve is back");
            BoxesShouldMatch(await BoxAsync(client, wall), boxBefore, OneMillimetre, "the body is back");

            JsonElement kept = await ModifyAsync(client, wall, ("locationLine", "finish_face_interior"), ("keepLocationCurve", true));
            await UndoAsync(client, kept);
            CurveY(await ProbeAsync(client, wall)).Should().BeApproximately(CurveY(before), OneMillimetre);
            BoxesShouldMatch(await BoxAsync(client, wall), boxBefore, OneMillimetre, "the body is back after a kept curve");

            JsonElement attach = await ModifyAsync(client, wall, ("attachTop", new[] { roof }));
            WallOf(attach).GetProperty("zMax").GetDouble().Should().BeGreaterThan(before.GetProperty("zMax").GetDouble() + 0.3);
            await UndoAsync(client, attach);
            JsonElement afterAttach = await ProbeAsync(client, wall);
            afterAttach.TryGetProperty("attachedTop", out _).Should().BeFalse("the attachment is undone");
            afterAttach.GetProperty("zMax").GetDouble().Should().BeApproximately(before.GetProperty("zMax").GetDouble(), Tolerance);

            // A detach is undone too: the wall is attached again.
            _ = await ModifyAsync(client, wall, ("attachTop", new[] { roof }));
            JsonElement detach = await ModifyAsync(client, wall, ("detach", "all"));
            await UndoAsync(client, detach);
            (await ProbeAsync(client, wall)).GetProperty("attachedTop").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(roof);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task One_undo_restores_the_location_line_and_the_curve_of_an_arc_wall()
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
                    ["points"] = new[] { new[] { 1700.0, 2000.0 }, new[] { 1710.0, 2000.0 } },
                    ["arcs"] = new[] { new Dictionary<string, object?> { ["segment"] = 1, ["through"] = new[] { 1705.0, 2005.0 } } },
                    ["typeId"] = scene.WallType,
                    ["baseLevelId"] = scene.Level,
                    ["height"] = 2.5,
                    ["idempotencyKey"] = NewKey("arc-undo"),
                });
            cleanup.AddRange(Created(created));
            long wall = cleanup[0];
            JsonElement before = await ProbeAsync(client, wall);
            JsonElement boxBefore = await BoxAsync(client, wall);

            JsonElement response = await ModifyAsync(client, wall, ("locationLine", "finish_face_exterior"));
            await UndoAsync(client, response);

            JsonElement after = await ProbeAsync(client, wall);
            after.GetProperty("radius").GetDouble().Should().BeApproximately(before.GetProperty("radius").GetDouble(), OneMillimetre);
            after.GetProperty("center").GetProperty("y").GetDouble().Should().BeApproximately(before.GetProperty("center").GetProperty("y").GetDouble(), OneMillimetre);
            after.GetProperty("locationLine").GetString().Should().Be(before.GetProperty("locationLine").GetString());
            BoxesShouldMatch(await BoxAsync(client, wall), boxBefore, OneMillimetre, "the body is back");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    private sealed record Scene(long Level, long WallType, long? CurtainWallType);

    private static async Task<Scene> SetUpAsync(McpClient client)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Walls", ["limit"] = 200 });
        Dictionary<string, long> byName = [];
        foreach (JsonElement item in types.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            _ = byName.TryAdd(item.GetProperty("name").GetString()!, item.GetProperty("element").GetProperty("id").GetInt64());
        }

        Assert.SkipUnless(byName.ContainsKey(WallTypeName), "Requires BIMproxy-Test-School.rvt (type " + WallTypeName + ").");
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        long lowest = levels.Values.OrderBy(l => l.Elevation).First().Id;
        return new Scene(lowest, byName[WallTypeName], byName.TryGetValue(CurtainWallTypeName, out long curtain) ? curtain : null);
    }

    private static async Task<List<long>> CreateWallsAsync(McpClient client, Scene scene, double[][] points, List<long> cleanup, long? typeId = null, double height = 2.5, bool closed = false)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["points"] = points,
            ["typeId"] = typeId ?? scene.WallType,
            ["baseLevelId"] = scene.Level,
            ["height"] = height,
            ["idempotencyKey"] = NewKey("walls"),
        };
        if (closed)
        {
            arguments["closed"] = true;
        }

        // A curtain wall adds its panels and mullions to the created elements: the walls are the ones the summaries name.
        JsonElement response = await CallSuccessAsync(client, "create_wall", arguments);
        cleanup.AddRange(Created(response));
        return [.. WallsOf(response).Select(w => w.GetProperty("element").GetProperty("id").GetInt64())];
    }

    // A rectangle of four walls, the east one first.
    private static async Task<long[]> CreateRoomAsync(McpClient client, Scene scene, double x, double y, List<long> cleanup)
    {
        double[][] points = [[x, y], [x + 8, y], [x + 8, y + 6], [x, y + 6]];
        List<long> ids = await CreateWallsAsync(client, scene, points, cleanup, closed: true);
        ids.Should().HaveCount(4);

        // The east wall is the one whose curve lies on x + 8, whatever the order of the answer.
        long east = 0;
        foreach (long id in ids)
        {
            JsonElement wall = await ProbeAsync(client, id);
            JsonElement ends = wall.GetProperty("locationCurve").GetProperty("points");
            if (Math.Abs(ends[0].GetProperty("x").GetDouble() - (x + 8)) < Tolerance && Math.Abs(ends[1].GetProperty("x").GetDouble() - (x + 8)) < Tolerance)
            {
                east = id;
            }
        }

        east.Should().NotBe(0, "the room has an east wall");
        return [east, .. ids.Where(id => id != east)];
    }

    // A hip roof 30 degrees, 3 m above the level: its eaves are 2 m outside the room on three sides and 4 m on the east side.
    private static async Task<long> CreateRoofAsync(McpClient client, Scene scene, double x, double y, List<long> cleanup)
    {
        JsonElement roof = await CallSuccessAsync(
            client,
            "create_roof",
            new Dictionary<string, object?>
            {
                ["outline"] = new[] { new[] { x - 2, y - 2 }, new[] { x + 12, y - 2 }, new[] { x + 12, y + 8 }, new[] { x - 2, y + 8 } },
                ["levelId"] = scene.Level,
                ["slopeDegrees"] = 30,
                ["offset"] = 3.0,
                ["idempotencyKey"] = NewKey("roof"),
            });
        long id = roof.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();
        cleanup.Add(id);
        return id;
    }

    private static Dictionary<string, object?> Arguments(long[] ids, params (string Name, object? Value)[] changes)
    {
        var arguments = new Dictionary<string, object?> { ["ids"] = ids, ["idempotencyKey"] = NewKey("modify") };
        foreach ((string name, object? value) in changes)
        {
            arguments[name] = value;
        }

        return arguments;
    }

    private static Task<JsonElement> ModifyAsync(McpClient client, long id, params (string Name, object? Value)[] changes) =>
        ModifyAsync(client, new[] { id }, changes);

    private static Task<JsonElement> ModifyAsync(McpClient client, long[] ids, params (string Name, object? Value)[] changes) =>
        CallSuccessAsync(client, "modify_wall", Arguments(ids, changes));

    // The state of a wall as Revit holds it: a dry run that changes nothing returns the summary.
    private static async Task<JsonElement> ProbeAsync(McpClient client, long id) =>
        WallOf(await CallSuccessAsync(client, "modify_wall", new Dictionary<string, object?> { ["ids"] = new[] { id }, ["baseOffset"] = 0.0, ["dryRun"] = true, ["idempotencyKey"] = NewKey("probe") }));

    private static async Task UndoAsync(McpClient client, JsonElement write)
    {
        string callId = write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
    }

    private static JsonElement[] WallsOf(JsonElement response) =>
        [.. response.GetProperty("data").GetProperty("data").GetProperty("walls").EnumerateArray()];

    private static bool Has(JsonElement element, string name) => element.TryGetProperty(name, out _);

    private static JsonElement WallOf(JsonElement response) => WallsOf(response).Single();

    private static void NoValueNotApplied(JsonElement response)
    {
        if (response.TryGetProperty("warnings", out JsonElement warnings))
        {
            warnings.EnumerateArray().Select(w => w.GetProperty("code").GetString()).Should().NotContain("value_not_applied");
        }
    }

    // Y of the first point of a straight east-west wall.
    private static double CurveY(JsonElement wall) =>
        wall.GetProperty("locationCurve").GetProperty("points")[0].GetProperty("y").GetDouble();

    private static double CentreY(JsonElement box) => (box.GetProperty("min").GetProperty("y").GetDouble() + box.GetProperty("max").GetProperty("y").GetDouble()) / 2;

    private static double ZOf(JsonElement box, string corner) => box.GetProperty(corner).GetProperty("z").GetDouble();

    private static void BoxesShouldMatch(JsonElement actual, JsonElement expected, double tolerance, string because)
    {
        foreach (string corner in new[] { "min", "max" })
        {
            foreach (string axis in new[] { "x", "y", "z" })
            {
                actual.GetProperty(corner).GetProperty(axis).GetDouble()
                    .Should().BeApproximately(expected.GetProperty(corner).GetProperty(axis).GetDouble(), tolerance, because + " (" + corner + "." + axis + ")");
            }
        }
    }

    private static bool BoxesDiffer(JsonElement actual, JsonElement expected, double minimum) =>
        new[] { "min", "max" }.SelectMany(corner => new[] { "x", "y", "z" }.Select(axis => (corner, axis)))
            .Any(c => Math.Abs(actual.GetProperty(c.corner).GetProperty(c.axis).GetDouble() - expected.GetProperty(c.corner).GetProperty(c.axis).GetDouble()) > minimum);

    private static async Task<JsonElement> BoxAsync(McpClient client, long id)
    {
        JsonElement geometry = await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?> { ["ids"] = new[] { id }, ["frame"] = "project", ["detail"] = "box" });
        return geometry.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box");
    }

    private static async Task<(bool IsError, JsonElement Json)> CallRawAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        return (result.IsError == true, document.RootElement.Clone());
    }
}
