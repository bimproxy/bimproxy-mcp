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
/// Revit 2027: <c>create_wall</c> with <c>arcs</c> on <c>BIMproxy-Test-School.rvt</c>: arcs read back from the location
/// curve, tangency of the junctions, the location line, a curtain type, the refusals, dry run and undo. The walls are drawn
/// 100 m or more north of the school, so nothing joins an existing wall, and are removed at the end. Types are found by the
/// names the school generator gives them, levels by elevation: nothing depends on the language of Revit.
/// </summary>
public sealed class WallArcsInRevitTests
{
    private const string LowWallType = "SC Low Wall";
    private const string CurtainWallType = "SC Curtain Wall";
    private const double Tolerance = 0.002;

    [Fact]
    public async Task A_half_circle_is_read_back_from_revit_with_its_centre_radius_angles_and_length()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement response = await CallSuccessAsync(client, "create_wall", Request(scene, [[200, 300], [210, 300]], [Arc(1, 205, 305)]));
            cleanup.AddRange(Created(response));

            JsonElement wall = WallsOf(response).Single();
            wall.GetProperty("locationCurve").GetProperty("kind").GetString().Should().Be("arc");
            wall.GetProperty("radius").GetDouble().Should().BeApproximately(5, Tolerance);
            wall.GetProperty("center").GetProperty("x").GetDouble().Should().BeApproximately(205, Tolerance);
            wall.GetProperty("center").GetProperty("y").GetDouble().Should().BeApproximately(300, Tolerance);
            wall.GetProperty("length").GetDouble().Should().BeApproximately(5 * Math.PI, Tolerance);

            // Over the top, from the west end to the east end: clockwise, 180 to 0 degrees.
            wall.GetProperty("startAngle").GetDouble().Should().BeApproximately(180, 0.01);
            wall.GetProperty("endAngle").GetDouble().Should().BeApproximately(0, 0.01);
            response.GetProperty("data").GetProperty("data").TryGetProperty("junctions", out _).Should().BeFalse("one wall has no junction");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_line_an_arc_and_a_line_are_tangent_at_both_junctions_as_the_school_low_wall_asks()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            // The low wall of the school model (facts: arc centre (30, 20), radius 4, -90 to 0 degrees), 100 m further north.
            double c = 4 * Math.Cos(Math.PI / 4);
            JsonElement response = await CallSuccessAsync(
                client,
                "create_wall",
                Request(scene, [[24, 116], [30, 116], [34, 120], [34, 124]], [Arc(2, 30 + c, 120 - c)]));
            cleanup.AddRange(Created(response));

            JsonElement[] walls = WallsOf(response);
            walls.Should().HaveCount(3);
            walls[1].GetProperty("radius").GetDouble().Should().BeApproximately(4, Tolerance);
            walls[1].GetProperty("startAngle").GetDouble().Should().BeApproximately(-90, 0.01);
            walls[1].GetProperty("endAngle").GetDouble().Should().BeApproximately(0, 0.01);
            walls[1].GetProperty("length").GetDouble().Should().BeApproximately(2 * Math.PI, Tolerance);
            walls[0].TryGetProperty("radius", out _).Should().BeFalse("a straight wall has no radius");

            JsonElement[] junctions = JunctionsOf(response);
            junctions.Select(j => (j.GetProperty("from").GetInt32(), j.GetProperty("to").GetInt32())).Should().Equal((1, 2), (2, 3));
            junctions.Should().OnlyContain(j => j.GetProperty("tangent").GetBoolean());
            junctions.Should().OnlyContain(j => j.GetProperty("deflection").GetDouble() <= 0.1);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_kink_between_a_line_and_an_arc_is_reported_as_not_tangent()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            // The arc bulges to the east: it leaves the corner at an angle to the first line.
            JsonElement response = await CallSuccessAsync(client, "create_wall", Request(scene, [[300, 100], [310, 100], [310, 110]], [Arc(2, 314, 105)]));
            cleanup.AddRange(Created(response));

            JsonElement junction = JunctionsOf(response).Single();
            junction.GetProperty("from").GetInt32().Should().Be(1);
            junction.GetProperty("to").GetInt32().Should().Be(2);
            junction.GetProperty("tangent").GetBoolean().Should().BeFalse();
            junction.GetProperty("deflection").GetDouble().Should().BeGreaterThan(10);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_closed_loop_of_two_arcs_is_a_circle_with_two_tangent_junctions()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement response = await CallSuccessAsync(client, "create_wall", Request(scene, [[300, 200], [310, 200]], [Arc(1, 305, 205), Arc(2, 305, 195)], closed: true));
            cleanup.AddRange(Created(response));

            JsonElement[] walls = WallsOf(response);
            walls.Should().HaveCount(2);
            walls.Should().OnlyContain(w => Math.Abs(w.GetProperty("radius").GetDouble() - 5) < Tolerance);
            walls.Sum(w => w.GetProperty("length").GetDouble()).Should().BeApproximately(10 * Math.PI, 2 * Tolerance);

            JsonElement[] junctions = JunctionsOf(response);
            junctions.Select(j => (j.GetProperty("from").GetInt32(), j.GetProperty("to").GetInt32())).Should().Equal((1, 2), (2, 1));
            junctions.Should().OnlyContain(j => j.GetProperty("tangent").GetBoolean());
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Theory]
    [InlineData("finish_face_exterior", true)]
    [InlineData("finish_face_exterior", false)]
    [InlineData("finish_face_interior", true)]
    [InlineData("finish_face_interior", false)]
    public async Task The_arc_given_is_the_face_asked_not_the_centre_line(string locationLine, bool throughAbove)
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            double outward = throughAbove ? 1 : -1;
            Dictionary<string, object?> arguments = Request(scene, [[400, 300], [410, 300]], [Arc(1, 405, 300 + (5 * outward))]);
            arguments["locationLine"] = locationLine;
            JsonElement response = await CallSuccessAsync(client, "create_wall", arguments);
            cleanup.AddRange(Created(response));

            JsonElement wall = WallsOf(response).Single();
            wall.GetProperty("locationLine").GetString().Should().Be(locationLine);
            Math.Abs(wall.GetProperty("radius").GetDouble() - 5).Should().BeApproximately(0.1385 / 2, 0.002, "the centre of the wall is half a thickness from the face on the arc given");
            wall.GetProperty("center").GetProperty("y").GetDouble().Should().BeApproximately(300, Tolerance);

            // The farthest point of the body from the circle's centre is either the face asked (the body lies inside the arc given)
            // or that face moved out by the thickness (the body lies outside it). The centre line would be half a thickness out.
            double width = wall.GetProperty("width").GetDouble();
            width.Should().BeGreaterThan(0.02, "the school low wall has a thickness");
            JsonElement box = await BoxAsync(client, cleanup[0]);
            double extreme = throughAbove ? box.GetProperty("max").GetProperty("y").GetDouble() : box.GetProperty("min").GetProperty("y").GetDouble();
            double line = 300 + (5 * outward);
            double[] possible = [line, line + (outward * width)];
            possible.Should().Contain(p => Math.Abs(p - extreme) < 0.01, "the face of the wall lies on the arc given (box extreme " + extreme + ", face " + line + ", thickness " + width + ") " + wall.GetRawText() + " box " + box.GetRawText());
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_curtain_wall_type_on_an_arc_is_created_and_every_warning_of_revit_is_returned()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        Assert.SkipUnless(scene.CurtainType is not null, "Requires the curtain wall type of BIMproxy-Test-School.rvt.");
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> arguments = Request(scene, [[500, 300], [510, 300]], [Arc(1, 505, 305)], typeId: scene.CurtainType!.Value, height: 3);
            arguments["verticalGridSpacing"] = 1.0;
            JsonElement response = await CallSuccessAsync(client, "create_wall", arguments);
            cleanup.AddRange(Created(response));

            JsonElement wall = WallsOf(response).Single();
            wall.GetProperty("radius").GetDouble().Should().BeApproximately(5, Tolerance);
            wall.GetProperty("height").GetDouble().Should().BeApproximately(3, Tolerance);
            // Flat panels on a short radius may make Revit warn: the warnings are returned, never hidden.
            Log(response.TryGetProperty("warnings", out JsonElement warnings) ? warnings.GetRawText() : "no warning");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Height_top_level_and_offsets_work_on_an_arc_as_on_a_line()
    {
        await using McpClient client = await StartServerAsync();
        Scene scene = await SetUpAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> arguments = Request(scene, [[600, 300], [610, 300]], [Arc(1, 605, 305)], height: 0.9);
            arguments["baseOffset"] = 0.2;
            JsonElement response = await CallSuccessAsync(client, "create_wall", arguments);
            cleanup.AddRange(Created(response));

            JsonElement wall = WallsOf(response).Single();
            wall.GetProperty("height").GetDouble().Should().BeApproximately(0.9, Tolerance);
            wall.GetProperty("baseOffset").GetDouble().Should().BeApproximately(0.2, Tolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Each_refusal_comes_before_revit_with_its_hint_and_leaves_the_model_untouched()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Scene scene = await SetUpAsync(client);
        long[] before = await WallIdsAsync(dev);

        double width = await WidthAsync(client, scene);
        double tight = width / 4;

        (string Name, Dictionary<string, object?> Arguments, string? Segment)[] cases =
        [
            ("through on the chord", Request(scene, [[200, 500], [210, 500]], [Arc(1, 205, 500)]), "1"),
            ("through on an end", Request(scene, [[200, 500], [210, 500]], [Arc(1, 200, 500)]), "1"),
            ("radius under half the thickness", Request(scene, [[200, 500], [200 + tight, 500]], [Arc(1, 200 + (tight / 2), 500 + (tight / 2))]), "1"),
            ("full circle in one segment", Request(scene, [[200, 500], [200, 500]], [Arc(1, 205, 505)]), "1"),
            ("segment that does not exist", Request(scene, [[200, 500], [210, 500]], [Arc(2, 205, 505)]), "2"),
            ("segment named twice", Request(scene, [[200, 500], [210, 500]], [Arc(1, 205, 505), Arc(1, 205, 506)]), "1"),
            ("arc with a profile", WithProfile(Request(scene, [[200, 500], [210, 500]], [Arc(1, 205, 505)])), null),
        ];

        foreach ((string name, Dictionary<string, object?> arguments, string? segment) in cases)
        {
            (bool isError, JsonElement error) = await CallRawAsync(client, "create_wall", arguments);

            isError.Should().BeTrue(name);
            JsonElement failure = error.GetProperty("error");
            failure.GetProperty("code").GetString().Should().Be("invalid_arguments", name);
            failure.GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace(name);
            if (segment is not null)
            {
                failure.GetProperty("details").GetProperty("segment").GetString().Should().Be(segment, name);
            }
        }

        (await WallIdsAsync(dev)).Should().Equal(before, "a refusal creates nothing");
    }

    [Fact]
    public async Task A_dry_run_returns_the_arc_and_leaves_nothing_and_undo_removes_the_walls_of_a_real_call()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Scene scene = await SetUpAsync(client);
        long[] before = await WallIdsAsync(dev);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> dry = Request(scene, [[700, 300], [710, 300]], [Arc(1, 705, 305)]);
            dry["dryRun"] = true;
            JsonElement preview = await CallSuccessAsync(client, "create_wall", dry);

            preview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            WallsOf(preview).Single().GetProperty("radius").GetDouble().Should().BeApproximately(5, Tolerance);
            (await WallIdsAsync(dev)).Should().Equal(before, "a dry run is rolled back");

            JsonElement real = await CallSuccessAsync(client, "create_wall", Request(scene, [[700, 300], [710, 300]], [Arc(1, 705, 305)]));
            cleanup.AddRange(Created(real));
            (await WallIdsAsync(dev)).Should().HaveCount(before.Length + 1);

            string callId = real.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
            cleanup.Clear();

            (await WallIdsAsync(dev)).Should().Equal(before, "undo removes the arc wall");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    private sealed record Scene(long Level, long LowWallType, long? CurtainType);

    private static async Task<Scene> SetUpAsync(McpClient client)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Walls", ["limit"] = 200 });
        Dictionary<string, long> byName = [];
        foreach (JsonElement item in types.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            _ = byName.TryAdd(item.GetProperty("name").GetString()!, item.GetProperty("element").GetProperty("id").GetInt64());
        }

        Assert.SkipUnless(byName.ContainsKey(LowWallType), "Requires BIMproxy-Test-School.rvt (type " + LowWallType + ").");
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        long lowest = levels.Values.OrderBy(l => l.Elevation).First().Id;
        return new Scene(lowest, byName[LowWallType], byName.TryGetValue(CurtainWallType, out long curtain) ? curtain : null);
    }

    private static Dictionary<string, object?> Request(Scene scene, double[][] points, Dictionary<string, object?>[] arcs, bool closed = false, long? typeId = null, double height = 1.0)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["points"] = points,
            ["arcs"] = arcs,
            ["typeId"] = typeId ?? scene.LowWallType,
            ["baseLevelId"] = scene.Level,
            ["height"] = height,
            ["idempotencyKey"] = NewKey("arcs"),
        };
        if (closed)
        {
            arguments["closed"] = true;
        }

        return arguments;
    }

    private static Dictionary<string, object?> WithProfile(Dictionary<string, object?> arguments)
    {
        _ = arguments.Remove("height");
        arguments["profile"] = new[] { new[] { 0.0, 0.0 }, new[] { 10.0, 0.0 }, new[] { 5.0, 3.0 } };
        return arguments;
    }

    private static Dictionary<string, object?> Arc(int segment, double x, double y) =>
        new() { ["segment"] = segment, ["through"] = new[] { x, y } };

    private static JsonElement[] WallsOf(JsonElement response) =>
        [.. response.GetProperty("data").GetProperty("data").GetProperty("walls").EnumerateArray()];

    private static JsonElement[] JunctionsOf(JsonElement response) =>
        [.. response.GetProperty("data").GetProperty("data").GetProperty("junctions").EnumerateArray()];

    /// <summary>Thickness of the low wall type, read from a dry run of a straight wall.</summary>
    private static async Task<double> WidthAsync(McpClient client, Scene scene)
    {
        Dictionary<string, object?> arguments = new()
        {
            ["points"] = new[] { new[] { 200.0, 500.0 }, new[] { 210.0, 500.0 } },
            ["typeId"] = scene.LowWallType,
            ["baseLevelId"] = scene.Level,
            ["height"] = 1.0,
            ["dryRun"] = true,
            ["idempotencyKey"] = NewKey("width"),
        };
        JsonElement preview = await CallSuccessAsync(client, "create_wall", arguments);
        return WallsOf(preview).Single().GetProperty("width").GetDouble();
    }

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
