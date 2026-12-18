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
/// Revit 2027: <c>create_roof</c> with a slope per edge and by extrusion, on <c>BIMproxy-Test-School.rvt</c>. The slopes are read
/// from the faces of the roof (the response gives them, <c>get_element_geometry</c> at detail <c>faces</c> confirms), never from
/// the request. Every roof is drawn 200 m or more from the school and removed at the end. The level is found by elevation and
/// the elements by category: nothing depends on the language of Revit.
/// </summary>
public sealed class RoofSlopesInRevitTests
{
    private const double SlopeTolerance = 0.1;
    private const double ElevationTolerance = 0.02;

    // The butterfly of the school facts: eaves at 4.5 m on both sides, 8 degrees down to a valley 6 m from each eave.
    private const double Eave = 4.5;
    private const double ValleyAlong = 6;
    private const double Rise = 0.843245;

    [Fact]
    public async Task A_mono_pitch_slopes_one_edge_and_has_one_sloped_top_face()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            // 10 m (x) by 6 m (y); the south edge (segment 1) slopes up at 10 degrees: the roof is one plane.
            Dictionary<string, object?> arguments = Footprint(level, [[200, 300], [210, 300], [210, 306], [200, 306]]);
            arguments["edges"] = new[] { Edge(1, 10) };
            JsonElement response = await CallSuccessAsync(client, "create_roof", arguments);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("slopeEdges").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(1);
            result.GetProperty("slopeDegrees").GetDouble().Should().BeApproximately(10, SlopeTolerance);
            JsonElement[] top = TopFaces(result);
            top.Should().ContainSingle("one sloped edge makes one sloped plane");
            top[0].GetProperty("slopeDegrees").GetDouble().Should().BeApproximately(10, SlopeTolerance);
            double rise = top[0].GetProperty("zMax").GetDouble() - top[0].GetProperty("zMin").GetDouble();
            rise.Should().BeApproximately(6 * Math.Tan(10 * Math.PI / 180), ElevationTolerance, "the plane rises over the 6 m between the south and north edges");
            await AssertFacesMatchAsync(client, cleanup[0], top);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_gable_slopes_two_opposite_edges_to_a_ridge_and_the_ends_stay_vertical()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            // The long edges (segments 1 and 3) slope at 30 degrees; the 8 m ridge is 3 m from each of them.
            Dictionary<string, object?> arguments = Footprint(level, [[220, 300], [230, 300], [230, 306], [220, 306]]);
            arguments["edges"] = new[] { Edge(1, 30), Edge(3, 30) };
            JsonElement response = await CallSuccessAsync(client, "create_roof", arguments);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("slopeEdges").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(1, 3);
            JsonElement[] top = TopFaces(result);
            top.Should().HaveCount(2);
            top.Should().OnlyContain(f => Math.Abs(f.GetProperty("slopeDegrees").GetDouble() - 30) < SlopeTolerance);
            double ridge = top.Max(f => f.GetProperty("zMax").GetDouble());
            double eaves = top.Min(f => f.GetProperty("zMin").GetDouble());
            (ridge - eaves).Should().BeApproximately(3 * Math.Tan(30 * Math.PI / 180), ElevationTolerance);
            await AssertFacesMatchAsync(client, cleanup[0], top);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Two_different_slopes_on_two_edges_give_two_faces_each_with_its_own_slope()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> arguments = Footprint(level, [[240, 300], [250, 300], [250, 310], [240, 310]]);
            arguments["slopeDegrees"] = 15;
            arguments["edges"] = new[] { Edge(1, null), Edge(3, 25) };
            JsonElement response = await CallSuccessAsync(client, "create_roof", arguments);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("slopeEdges").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(1, 3);
            result.TryGetProperty("slopeDegrees", out JsonElement single).Should().BeFalse("two slopes have no single angle: " + single);
            double[] slopes = [.. TopFaces(result).Select(f => f.GetProperty("slopeDegrees").GetDouble()).Order()];
            slopes.Should().HaveCount(2);
            slopes[0].Should().BeApproximately(15, SlopeTolerance, "the edge without slope of its own takes the root's");
            slopes[1].Should().BeApproximately(25, SlopeTolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_hip_roof_takes_the_root_slope_on_every_edge_as_in_the_earlier_release()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> arguments = Footprint(level, [[260, 300], [270, 300], [270, 306], [260, 306]]);
            arguments["slopeDegrees"] = 20;
            JsonElement response = await CallSuccessAsync(client, "create_roof", arguments);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("slopeEdges").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(1, 2, 3, 4);
            result.GetProperty("slopeDegrees").GetDouble().Should().BeApproximately(20, SlopeTolerance);
            JsonElement[] top = TopFaces(result);
            top.Should().HaveCount(4);
            top.Should().OnlyContain(f => Math.Abs(f.GetProperty("slopeDegrees").GetDouble() - 20) < SlopeTolerance);
            await AssertFacesMatchAsync(client, cleanup[0], top);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_butterfly_by_extrusion_slopes_two_faces_down_to_a_valley_at_the_elevation_of_the_profile()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelWithElevationAsync(client);
        var cleanup = new List<long>();
        try
        {
            // Along the line (south to north) the profile is a V: 4.5 m at both ends, 8 degrees down to the valley at 6 m.
            // The 16 m of extrusion go to the left of the line (west).
            JsonElement response = await CallSuccessAsync(client, "create_roof", Butterfly(level, 300, 0, 16));
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("edgeCount").GetInt32().Should().Be(2);
            JsonElement[] top = TopFaces(result);
            top.Should().HaveCount(2);
            top.Should().OnlyContain(f => Math.Abs(f.GetProperty("slopeDegrees").GetDouble() - 8) < SlopeTolerance);

            // Which face the profile is: the lowest point of the top faces is the valley of the profile, the highest the eaves.
            double valley = top.Min(f => f.GetProperty("zMin").GetDouble());
            double eaves = top.Max(f => f.GetProperty("zMax").GetDouble());
            Log("butterfly: top faces from " + valley + " to " + eaves + " (profile: " + (elevation + Eave - Rise) + " to " + (elevation + Eave) + ")");
            valley.Should().BeApproximately(elevation + Eave - Rise, ElevationTolerance, "the profile is the top face of the roof");
            eaves.Should().BeApproximately(elevation + Eave, ElevationTolerance);

            // Each face is 16 m long and 6 m of plan wide: 6 / cos(8 degrees).
            top.Should().OnlyContain(f => Math.Abs(f.GetProperty("area").GetDouble() - (16 * ValleyAlong / Math.Cos(8 * Math.PI / 180))) < 0.05);
            await AssertFacesMatchAsync(client, cleanup[0], top);

            // The level of the roof is its reference level parameter: the level check does not list it.
            JsonElement withoutLevel = await CallSuccessAsync(client, "run_tool", AcceptanceSupport.Gateway("qa_check", new() { ["check"] = "elements_without_level" }));
            long roofId = result.GetProperty("element").GetProperty("id").GetInt64();
            withoutLevel.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).Should().NotContain(roofId);

            // The reference plane the call made is listed among the created elements and removed with them.
            cleanup.Count.Should().BeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task An_inverted_v_is_a_gable_and_one_line_is_a_mono_pitch()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelWithElevationAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> gable = Extruded(level, [[0, 3], [5, 5.9], [10, 3]], [[320, 300], [320, 310]], 0, 12);
            JsonElement gableResponse = await CallSuccessAsync(client, "create_roof", gable);
            cleanup.AddRange(Created(gableResponse));
            JsonElement[] gableTop = TopFaces(gableResponse.GetProperty("data").GetProperty("data"));
            gableTop.Should().HaveCount(2);
            gableTop.Max(f => f.GetProperty("zMax").GetDouble()).Should().BeApproximately(elevation + 5.9, ElevationTolerance, "an inverted V has its ridge on top");

            Dictionary<string, object?> mono = Extruded(level, [[0, 3], [8, 4.4]], [[340, 300], [340, 310]], 0, 12);
            JsonElement monoResponse = await CallSuccessAsync(client, "create_roof", mono);
            cleanup.AddRange(Created(monoResponse));
            JsonElement[] monoTop = TopFaces(monoResponse.GetProperty("data").GetProperty("data"));
            monoTop.Should().ContainSingle();
            monoTop[0].GetProperty("slopeDegrees").GetDouble().Should().BeApproximately(Math.Atan2(1.4, 8) * 180 / Math.PI, SlopeTolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task The_extent_is_to_the_left_of_the_line_whatever_the_orientation_of_the_plane()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelWithElevationAsync(client);
        var cleanup = new List<long>();
        try
        {
            // The line runs north; its left is west. Extruded from 2 m to 6 m on the left, the roof lies between x = 354 and x = 358.
            JsonElement response = await CallSuccessAsync(client, "create_roof", Extruded(level, [[0, 3], [8, 3]], [[360, 300], [360, 308]], 2, 6));
            cleanup.AddRange(Created(response));
            JsonElement box = (await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?> { ["ids"] = new[] { cleanup[0] } }))
                .GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box");

            box.GetProperty("min").GetProperty("x").GetDouble().Should().BeApproximately(354, ElevationTolerance);
            box.GetProperty("max").GetProperty("x").GetDouble().Should().BeApproximately(358, ElevationTolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task An_arc_in_the_profile_makes_a_curved_roof_and_the_sketch_keeps_the_true_arc()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelWithElevationAsync(client);
        var cleanup = new List<long>();
        try
        {
            // A 12 m chord with a 3 m rise: a circle of radius 7.5.
            Dictionary<string, object?> arguments = Extruded(level, [[0, 3], [12, 3]], [[380, 300], [380, 312]], 0, 10);
            arguments["arcs"] = new[] { new Dictionary<string, object?> { ["segment"] = 1, ["through"] = new[] { 6.0, 6.0 } } };
            JsonElement response = await CallSuccessAsync(client, "create_roof", arguments);
            cleanup.AddRange(Created(response));

            AssertNoWarnings(response);
            response.GetProperty("data").GetProperty("data").GetProperty("area").GetDouble().Should().BeGreaterThan(120, "a curved surface is longer than its 12 m chord over 10 m");
            JsonElement sketch = await CallSuccessAsync(client, "get_sketch", new Dictionary<string, object?> { ["ids"] = new[] { cleanup[0] } });
            JsonElement[] curves = [.. sketch.GetProperty("data").GetProperty("elements")[0].GetProperty("loops")[0].EnumerateArray()];
            curves.Should().ContainSingle();
            curves[0].GetProperty("kind").GetString().Should().Be("arc");
            curves[0].GetProperty("radius").GetDouble().Should().BeApproximately(7.5, 0.002);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Each_refusal_comes_before_revit_with_its_hint_and_creates_nothing()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        long roofs = await CountAsync(client, "OST_Roofs");
        long planes = await CountAsync(client, "OST_CLines");
        double[][] square = [[400, 300], [410, 300], [410, 310], [400, 310]];
        double[][] v = [[0, 4.5], [6, 3.6], [12, 4.5]];
        double[][] line = [[420, 300], [420, 312]];

        (string Name, Dictionary<string, object?> Arguments)[] cases =
        [
            ("a closed profile", Extruded(level, [[0, 3], [6, 5], [12, 3], [0, 3]], line, 0, 10)),
            ("edges with kind extrusion", With(Extruded(level, v, line, 0, 10), "edges", new[] { Edge(1, 10) })),
            ("an outline with kind extrusion", With(Extruded(level, v, line, 0, 10), "outline", square)),
            ("a slope with kind extrusion", With(Extruded(level, v, line, 0, 10), "slopeDegrees", 10)),
            ("an extrusion without line", Without(Extruded(level, v, line, 0, 10), "line")),
            ("an extrusion without end", Without(Extruded(level, v, line, 0, 10), "end")),
            ("an extrusion without depth", Extruded(level, v, line, 4, 4)),
            ("a line of one point", Extruded(level, v, [[420, 300], [420, 300]], 0, 10)),
            ("a profile that crosses itself", Extruded(level, [[0, 0], [10, 10], [10, 0], [0, 10]], line, 0, 10)),
            ("a profile of one point", Extruded(level, [[0, 3]], line, 0, 10)),
            ("an unknown kind", With(Footprint(level, square), "kind", "dome")),
            ("a profile with a footprint roof", With(Footprint(level, square), "profile", v)),
            ("an edge that does not exist", With(Footprint(level, square), "edges", new[] { Edge(5, 10) })),
            ("an edge named twice", With(Footprint(level, square), "edges", new[] { Edge(1, 10), Edge(1, 20) })),
            ("an edge without slope", With(Footprint(level, square), "edges", new[] { Edge(1, null) })),
            ("a slope of 80 degrees", With(Footprint(level, square), "edges", new[] { Edge(1, 80) })),
            ("no edge", With(Footprint(level, square), "edges", Array.Empty<object>())),
            ("edges with wallIds", new Dictionary<string, object?> { ["wallIds"] = new long[] { 1, 2, 3 }, ["edges"] = new[] { Edge(1, 10) }, ["levelId"] = level, ["idempotencyKey"] = NewKey("refusal") }),
        ];

        foreach ((string name, Dictionary<string, object?> arguments) in cases)
        {
            await RearmCircuitBreakerAsync();
            CallToolResult result = await client.CallToolRoutedAsync("create_roof", arguments, cancellationToken: TestContext.Current.CancellationToken);
            result.IsError.Should().BeTrue(name);
            using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
            JsonElement failure = document.RootElement.GetProperty("error");
            failure.GetProperty("code").GetString().Should().Be("invalid_arguments", name);
            failure.GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace(name);
        }

        (await CountAsync(client, "OST_Roofs")).Should().Be(roofs, "a refusal creates no roof");
        (await CountAsync(client, "OST_CLines")).Should().Be(planes, "a refusal leaves no reference plane");
    }

    [Fact]
    public async Task A_dry_run_creates_nothing_and_undo_removes_the_roof_and_its_reference_plane()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        long roofs = await CountAsync(client, "OST_Roofs");
        long planes = await CountAsync(client, "OST_CLines");
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> dry = Butterfly(level, 440, 0, 16);
            dry["dryRun"] = true;
            JsonElement preview = await CallSuccessAsync(client, "create_roof", dry);

            preview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            TopFaces(preview.GetProperty("data").GetProperty("data")).Should().HaveCount(2, "the preview reads the faces before it rolls back");
            (await CountAsync(client, "OST_Roofs")).Should().Be(roofs, "a dry run is rolled back");
            (await CountAsync(client, "OST_CLines")).Should().Be(planes, "the reference plane of a dry run goes too");

            JsonElement real = await CallSuccessAsync(client, "create_roof", Butterfly(level, 440, 0, 16));
            cleanup.AddRange(Created(real));
            (await CountAsync(client, "OST_Roofs")).Should().Be(roofs + 1);
            (await CountAsync(client, "OST_CLines")).Should().Be(planes + 1, "the call made the plane the API needs");

            string callId = real.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
            cleanup.Clear();

            (await CountAsync(client, "OST_Roofs")).Should().Be(roofs, "undo removes the roof");
            (await CountAsync(client, "OST_CLines")).Should().Be(planes, "and its reference plane");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    // The butterfly of the school facts, drawn along the line from (x, 300) to (x, 312): eaves at both ends, the valley in the middle.
    private static Dictionary<string, object?> Butterfly(long level, double x, double start, double end) =>
        Extruded(level, [[0, Eave], [ValleyAlong, Eave - Rise], [12, Eave]], [[x, 300], [x, 312]], start, end);

    private static Dictionary<string, object?> Extruded(long level, double[][] profile, double[][] line, double start, double end) =>
        new()
        {
            ["kind"] = "extrusion",
            ["profile"] = profile,
            ["line"] = line,
            ["start"] = start,
            ["end"] = end,
            ["levelId"] = level,
            ["idempotencyKey"] = NewKey("roof"),
        };

    private static Dictionary<string, object?> Footprint(long level, double[][] outline) =>
        new()
        {
            ["outline"] = outline,
            ["levelId"] = level,
            ["idempotencyKey"] = NewKey("roof"),
        };

    private static Dictionary<string, object?> With(Dictionary<string, object?> arguments, string name, object? value)
    {
        arguments[name] = value;
        return arguments;
    }

    private static Dictionary<string, object?> Without(Dictionary<string, object?> arguments, string name)
    {
        arguments.Remove(name);
        return arguments;
    }

    private static Dictionary<string, object?> Edge(int segment, double? slope) =>
        slope is { } value
            ? new Dictionary<string, object?> { ["segment"] = segment, ["slopeDegrees"] = value }
            : new Dictionary<string, object?> { ["segment"] = segment };

    private static JsonElement[] TopFaces(JsonElement result) =>
        result.TryGetProperty("topFaces", out JsonElement faces) ? [.. faces.EnumerateArray()] : [];

    private static void AssertNoWarnings(JsonElement response)
    {
        if (response.TryGetProperty("warnings", out JsonElement warnings))
        {
            // modelVersion is left out by these calls on purpose.
            warnings.EnumerateArray().Where(w => w.GetProperty("code").GetString() != "model_version_not_checked").Should().BeEmpty("the creation raises no warning: " + warnings.GetRawText());
        }
    }

    // The faces of the response are those a second read of the geometry gives.
    private static async Task AssertFacesMatchAsync(McpClient client, long roof, JsonElement[] top)
    {
        JsonElement geometry = await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?> { ["ids"] = new[] { roof }, ["detail"] = "faces" });
        JsonElement[] planes = [.. geometry.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("faces").EnumerateArray()
            .Where(f => f.GetProperty("kind").GetString() == "plane" && f.GetProperty("normal")[2].GetDouble() > 1e-6)];

        planes.Should().HaveCount(top.Length);
        double[] read = [.. planes.Select(f => f.GetProperty("slopeDegrees").GetDouble()).Order()];
        double[] given = [.. top.Select(f => f.GetProperty("slopeDegrees").GetDouble()).Order()];
        for (int i = 0; i < read.Length; i++)
        {
            read[i].Should().BeApproximately(given[i], 0.01);
        }
    }

    private static async Task<long> CountAsync(McpClient client, string category)
    {
        JsonElement found = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { category }, ["limit"] = 1, ["fields"] = Array.Empty<string>() });
        return found.GetProperty("data").GetProperty("totalCount").GetInt64();
    }

    // The lowest level of the model: the school has two, found by elevation.
    private static async Task<long> LowestLevelAsync(McpClient client) => (await LowestLevelWithElevationAsync(client)).Level;

    private static async Task<(long Level, double Elevation)> LowestLevelWithElevationAsync(McpClient client)
    {
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        (long id, double elevation) = levels.Values.OrderBy(l => l.Elevation).First();
        JsonElement roofTypes = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Roofs", ["limit"] = 1 });
        Assert.SkipUnless(roofTypes.GetProperty("data").GetProperty("items").GetArrayLength() > 0, "Requires BIMproxy-Test-School.rvt (a roof type).");
        return (id, elevation);
    }
}
