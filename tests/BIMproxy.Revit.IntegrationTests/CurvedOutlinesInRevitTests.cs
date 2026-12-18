// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: <c>create_floor</c>, <c>create_ceiling</c> and <c>create_roof</c> with <c>arcs</c> and <c>holes</c> on
/// <c>BIMproxy-Test-School.rvt</c>. Area and perimeter come from Revit, the sketch is read back with <c>get_sketch</c>. Every
/// element is drawn 200 m or more from the school and removed at the end. Levels are found by elevation and types by their
/// category: nothing depends on the language of Revit.
/// </summary>
public sealed class CurvedOutlinesInRevitTests
{
    private const string LowWallType = "SC Low Wall";
    private const double AreaTolerance = 0.01;
    private const double Tolerance = 0.002;

    [Fact]
    public async Task A_d_shaped_floor_has_the_area_and_perimeter_of_the_formula_and_its_arc_is_read_back()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            // 4 x 6 rectangle, east side a half circle of radius 3 centred on (204, 303).
            JsonElement response = await CallSuccessAsync(client, "create_floor", Floor(level, [[200, 300], [204, 300], [204, 306], [200, 306]], [Arc(2, 207, 303)]));
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("area").GetDouble().Should().BeApproximately(24 + (4.5 * Math.PI), AreaTolerance);
            result.GetProperty("perimeter").GetDouble().Should().BeApproximately(4 + 6 + 4 + (3 * Math.PI), AreaTolerance);
            result.GetProperty("edgeCount").GetInt32().Should().Be(4);

            JsonElement[][] loops = await LoopsAsync(client, cleanup);
            loops.Should().HaveCount(1);
            loops[0].Should().HaveCount(4);
            JsonElement arc = loops[0].Single(c => c.GetProperty("kind").GetString() == "arc");
            arc.GetProperty("radius").GetDouble().Should().BeApproximately(3, Tolerance);
            Xy(arc.GetProperty("center")).Should().Be((204.0, 303.0), "the arc of the sketch is the arc given, not a polyline");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_floor_with_a_round_hole_made_of_two_arcs_returns_two_loops_and_the_area_without_the_hole()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> arguments = Floor(level, [[210, 300], [220, 300], [220, 310], [210, 310]], null);
            arguments["holes"] = new[] { Hole([[213, 305], [217, 305]], [Arc(1, 215, 307), Arc(2, 215, 303)]) };
            JsonElement response = await CallSuccessAsync(client, "create_floor", arguments);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("area").GetDouble().Should().BeApproximately(100 - (4 * Math.PI), AreaTolerance);
            result.GetProperty("edgeCount").GetInt32().Should().Be(4, "the count is the outer loop's");

            // Whether Revit counts the edge of the opening in the perimeter is Revit's: it is returned as read.
            double perimeter = result.GetProperty("perimeter").GetDouble();
            double[] possible = [40, 40 + (4 * Math.PI)];
            possible.Should().Contain(p => Math.Abs(p - perimeter) < AreaTolerance, "the perimeter is read from Revit (" + perimeter + ")");
            Log("perimeter of a floor with one hole: " + perimeter);

            JsonElement[][] loops = await LoopsAsync(client, cleanup);
            loops.Should().HaveCount(2);
            loops[0].Should().HaveCount(4, "the outer loop comes first");
            loops[1].Should().HaveCount(2).And.OnlyContain(c => c.GetProperty("kind").GetString() == "arc");
            loops[1].Should().OnlyContain(c => Math.Abs(c.GetProperty("radius").GetDouble() - 2) < Tolerance);
            Xy(loops[1][0].GetProperty("center")).Should().Be((215.0, 305.0));
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_ceiling_with_one_arc_is_created_at_its_height_and_the_arc_is_read_back()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        Assert.SkipUnless(await CategoryHasTypesAsync(client, "OST_Ceilings"), "Requires a ceiling type in the model.");
        var cleanup = new List<long>();
        try
        {
            // The bottom edge is a half circle of radius 2 under a 4 x 4 square.
            Dictionary<string, object?> arguments = Floor(level, [[230, 300], [234, 300], [234, 304], [230, 304]], [Arc(1, 232, 298)]);
            arguments["offset"] = 2.6;
            JsonElement response = await CallSuccessAsync(client, "create_ceiling", arguments);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("offset").GetDouble().Should().BeApproximately(2.6, Tolerance);
            if (result.TryGetProperty("area", out JsonElement area))
            {
                area.GetDouble().Should().BeApproximately(16 + (2 * Math.PI), AreaTolerance);
            }

            JsonElement[] loop = (await LoopsAsync(client, cleanup)).Single();
            loop.Should().HaveCount(4);
            loop.Single(c => c.GetProperty("kind").GetString() == "arc").GetProperty("radius").GetDouble().Should().BeApproximately(2, Tolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_flat_roof_on_an_outline_with_an_arc_has_no_sloped_edge_and_keeps_its_arc()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement response = await CallSuccessAsync(client, "create_roof", Floor(level, [[240, 300], [246, 300], [246, 306], [240, 306]], [Arc(2, 249, 303)]));
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("slopeEdges").GetArrayLength().Should().Be(0);
            result.GetProperty("slopeDegrees").GetDouble().Should().BeApproximately(0, 0.01);
            result.GetProperty("area").GetDouble().Should().BeApproximately(36 + (4.5 * Math.PI), AreaTolerance);

            JsonElement[] loop = (await LoopsAsync(client, cleanup)).Single();
            loop.Should().HaveCount(4);
            loop.Single(c => c.GetProperty("kind").GetString() == "arc").GetProperty("radius").GetDouble().Should().BeApproximately(3, Tolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_sloped_roof_puts_the_same_slope_on_straight_and_curved_edges_and_the_response_names_them()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> arguments = Floor(level, [[250, 300], [256, 300], [256, 306], [250, 306]], [Arc(2, 259, 303)]);
            arguments["slopeDegrees"] = 20;
            JsonElement response = await CallSuccessAsync(client, "create_roof", arguments);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("slopeEdges").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(1, 2, 3, 4);
            result.GetProperty("slopeDegrees").GetDouble().Should().BeApproximately(20, 0.01);
            result.GetProperty("area").GetDouble().Should().BeGreaterThan(36 + (4.5 * Math.PI), "a sloped surface is larger than its plan");

            JsonElement[] loop = (await LoopsAsync(client, cleanup)).Single();
            loop.Should().HaveCount(4);
            loop.Should().OnlyContain(c => c.GetProperty("definesSlope").GetBoolean());
            loop.Should().OnlyContain(c => Math.Abs(c.GetProperty("slopeDegrees").GetDouble() - 20) < 0.01, "an arc edge carries the slope too: a cone");
            loop.Single(c => c.GetProperty("kind").GetString() == "arc").GetProperty("radius").GetDouble().Should().BeApproximately(3, Tolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_roof_with_a_hole_slopes_the_outer_edges_only()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> arguments = Floor(level, [[260, 300], [270, 300], [270, 310], [260, 310]], null);
            arguments["slopeDegrees"] = 15;
            arguments["holes"] = new[] { Hole([[264, 304], [266, 304], [266, 306], [264, 306]], null) };
            JsonElement response = await CallSuccessAsync(client, "create_roof", arguments);
            cleanup.AddRange(Created(response));

            AssertNoWarnings(response);
            response.GetProperty("data").GetProperty("data").GetProperty("slopeEdges").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(1, 2, 3, 4);
            JsonElement[][] loops = await LoopsAsync(client, cleanup);
            loops.Should().HaveCount(2);
            loops[1].Should().OnlyContain(c => !DefinesSlope(c), "a hole defines no slope");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Wall_ids_with_an_arc_wall_give_a_loop_that_follows_its_location_curve()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        long lowWall = await TypeByNameAsync(client, "OST_Walls", LowWallType);
        var cleanup = new List<long>();
        try
        {
            // A 6 m square whose east wall is a half circle of radius 3 (the location line follows the arc).
            JsonElement walls = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 300.0, 300.0 }, new[] { 306.0, 300.0 }, new[] { 306.0, 306.0 }, new[] { 300.0, 306.0 } },
                ["arcs"] = new[] { Arc(2, 309, 303) },
                ["closed"] = true,
                ["typeId"] = lowWall,
                ["baseLevelId"] = level,
                ["height"] = 1.0,
                ["idempotencyKey"] = NewKey("outline-walls"),
            });
            long[] wallIds = [.. Created(walls)];
            cleanup.AddRange(wallIds);
            wallIds.Should().HaveCount(4);

            JsonElement response = await CallSuccessAsync(client, "create_floor", new Dictionary<string, object?>
            {
                ["wallIds"] = wallIds,
                ["levelId"] = level,
                ["idempotencyKey"] = NewKey("outline-floor"),
            });
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            result.GetProperty("area").GetDouble().Should().BeApproximately(36 + (4.5 * Math.PI), AreaTolerance);
            result.GetProperty("edgeCount").GetInt32().Should().Be(4);
            JsonElement[] loop = (await LoopsAsync(client, cleanup)).Single();
            loop.Single(c => c.GetProperty("kind").GetString() == "arc").GetProperty("radius").GetDouble().Should().BeApproximately(3, Tolerance);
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
        long before = await FloorCountAsync(client);
        double[][] square = [[400, 300], [410, 300], [410, 310], [400, 310]];

        (string Name, string Tool, Dictionary<string, object?> Arguments)[] cases =
        [
            ("an arc through another edge", "create_floor", Floor(level, [[400, 300], [406, 300], [406, 306], [400, 306]], [Arc(3, 403, 299.5)])),
            ("through on the chord", "create_floor", Floor(level, square, [Arc(1, 405, 300)])),
            ("through on an end", "create_floor", Floor(level, square, [Arc(1, 400, 300)])),
            ("a segment that does not exist", "create_floor", Floor(level, square, [Arc(5, 405, 296)])),
            ("one arc of a 2-point circle", "create_floor", Floor(level, [[400, 300], [404, 300]], [Arc(1, 402, 302)])),
            ("a hole outside the outline", "create_floor", WithHoles(Floor(level, square, null), Hole([[420, 300], [422, 300], [422, 302], [420, 302]], null))),
            ("a hole across the outline", "create_ceiling", WithOffset(WithHoles(Floor(level, square, null), Hole([[409, 304], [412, 304], [412, 306], [409, 306]], null)))),
            ("two holes that touch", "create_roof", WithHoles(Floor(level, square, null), Hole([[402, 302], [404, 302], [404, 304], [402, 304]], null), Hole([[404, 302], [406, 302], [406, 304], [404, 304]], null))),
            ("21 holes", "create_floor", WithHoles(Floor(level, square, null), [.. Enumerable.Range(0, 21).Select(i => Hole([[401 + (0.4 * i), 301], [401.3 + (0.4 * i), 301], [401.3 + (0.4 * i), 301.3]], null))])),
            ("arcs with wallIds", "create_floor", new Dictionary<string, object?> { ["wallIds"] = new long[] { 1, 2, 3 }, ["levelId"] = level, ["arcs"] = new[] { Arc(1, 405, 296) }, ["idempotencyKey"] = NewKey("refusal") }),
            ("outline and wallIds", "create_floor", new Dictionary<string, object?> { ["wallIds"] = new long[] { 1, 2, 3 }, ["outline"] = square, ["levelId"] = level, ["idempotencyKey"] = NewKey("refusal") }),
        ];

        foreach ((string name, string tool, Dictionary<string, object?> arguments) in cases)
        {
            await RearmCircuitBreakerAsync();
            CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
            result.IsError.Should().BeTrue(name);
            using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
            JsonElement failure = document.RootElement.GetProperty("error");
            failure.GetProperty("code").GetString().Should().Be("invalid_arguments", name);
            failure.GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace(name);
        }

        (await FloorCountAsync(client)).Should().Be(before, "a refusal creates nothing");
    }

    [Fact]
    public async Task A_dry_run_returns_area_and_perimeter_and_leaves_nothing_and_undo_removes_a_real_call()
    {
        await using McpClient client = await StartServerAsync();
        long level = await LowestLevelAsync(client);
        long before = await FloorCountAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> dry = Floor(level, [[500, 300], [504, 300], [504, 306], [500, 306]], [Arc(2, 507, 303)]);
            dry["dryRun"] = true;
            JsonElement preview = await CallSuccessAsync(client, "create_floor", dry);

            preview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            preview.GetProperty("data").GetProperty("data").GetProperty("area").GetDouble().Should().BeApproximately(24 + (4.5 * Math.PI), AreaTolerance);
            (await FloorCountAsync(client)).Should().Be(before, "a dry run is rolled back");

            JsonElement real = await CallSuccessAsync(client, "create_floor", Floor(level, [[500, 300], [504, 300], [504, 306], [500, 306]], [Arc(2, 507, 303)]));
            cleanup.AddRange(Created(real));
            (await FloorCountAsync(client)).Should().Be(before + 1);

            string callId = real.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
            cleanup.Clear();

            (await FloorCountAsync(client)).Should().Be(before, "undo removes the floor");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    private static Dictionary<string, object?> Floor(long level, double[][] outline, Dictionary<string, object?>[]? arcs)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["levelId"] = level,
            ["outline"] = outline,
            ["idempotencyKey"] = NewKey("outline"),
        };
        if (arcs is not null)
        {
            arguments["arcs"] = arcs;
        }

        return arguments;
    }

    private static Dictionary<string, object?> WithHoles(Dictionary<string, object?> arguments, params Dictionary<string, object?>[] holes)
    {
        arguments["holes"] = holes;
        return arguments;
    }

    private static Dictionary<string, object?> WithOffset(Dictionary<string, object?> arguments)
    {
        arguments["offset"] = 2.6;
        return arguments;
    }

    private static Dictionary<string, object?> Hole(double[][] outline, Dictionary<string, object?>[]? arcs)
    {
        var hole = new Dictionary<string, object?> { ["outline"] = outline };
        if (arcs is not null)
        {
            hole["arcs"] = arcs;
        }

        return hole;
    }

    private static Dictionary<string, object?> Arc(int segment, double x, double y) =>
        new() { ["segment"] = segment, ["through"] = new[] { x, y } };

    private static bool DefinesSlope(JsonElement curve) => curve.TryGetProperty("definesSlope", out JsonElement defines) && defines.GetBoolean();

    private static void AssertNoWarnings(JsonElement response)
    {
        if (response.TryGetProperty("warnings", out JsonElement warnings))
        {
            // modelVersion is left out by these calls on purpose.
            JsonElement[] raised = [.. warnings.EnumerateArray().Where(w => w.GetProperty("code").GetString() != "model_version_not_checked")];
            raised.Should().BeEmpty("the creation raises no warning: " + warnings.GetRawText());
        }
    }

    private static (double X, double Y) Xy(JsonElement point) => (Math.Round(point[0].GetDouble(), 3), Math.Round(point[1].GetDouble(), 3));

    // The loops of the sketch, outer first.
    private static async Task<JsonElement[][]> LoopsAsync(McpClient client, IReadOnlyList<long> ids)
    {
        // A creation lists every element Revit added (the sketch too, and many more for a roof): ask 20 at a time and take the item that has loops.
        var candidates = new List<JsonElement>();
        var seen = new StringBuilder();
        foreach (long[] chunk in ids.Chunk(20))
        {
            JsonElement sketch = await CallSuccessAsync(client, "get_sketch", new Dictionary<string, object?> { ["ids"] = chunk });
            seen.Append(sketch.GetRawText());
            candidates.AddRange(sketch.GetProperty("data").GetProperty("elements").EnumerateArray().Where(e => e.TryGetProperty("loops", out JsonElement l) && l.ValueKind == JsonValueKind.Array));
        }

        candidates.Should().NotBeEmpty("ids " + string.Join(",", ids) + ": " + seen);
        JsonElement item = candidates[0];
        item.TryGetProperty("loops", out JsonElement loops).Should().BeTrue(item.GetRawText());
        return [.. loops.EnumerateArray().Select(l => l.EnumerateArray().ToArray())];
    }

    private static async Task<long> FloorCountAsync(McpClient client)
    {
        JsonElement floors = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Floors" }, ["limit"] = 1, ["fields"] = Array.Empty<string>() });
        return floors.GetProperty("data").GetProperty("totalCount").GetInt64();
    }

    private static async Task<bool> CategoryHasTypesAsync(McpClient client, string category)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = category, ["limit"] = 1 });
        return types.GetProperty("data").GetProperty("items").GetArrayLength() > 0;
    }

    private static async Task<long> TypeByNameAsync(McpClient client, string category, string name)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = category, ["limit"] = 200 });
        JsonElement? found = types.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(t => t.GetProperty("name").GetString() == name);
        Assert.SkipUnless(found is { ValueKind: JsonValueKind.Object }, "Requires BIMproxy-Test-School.rvt (type " + name + ").");
        return found!.Value.GetProperty("element").GetProperty("id").GetInt64();
    }

    // The lowest level of the model: the school has two, found by elevation.
    private static async Task<long> LowestLevelAsync(McpClient client)
    {
        await TypeByNameAsync(client, "OST_Walls", LowWallType);
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        return levels.Values.OrderBy(l => l.Elevation).First().Id;
    }
}
