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
/// Revit 2027: <c>create_hosted_sweep</c> (gutter, fascia, slab edge, wall sweep, reveal) on <c>BIMproxy-Test-School.rvt</c>. Hosts
/// are made by the tests 200 m or more from the school and removed at the end; edges are designated by a point, types found by
/// category: nothing depends on the language of Revit. Which edge Revit accepts for each kind is written to the test output.
/// </summary>
public sealed class HostedSweepsInRevitTests
{
    private const double LengthTolerance = 0.02;
    private const double Tolerance = 0.002;
    private const string WingWallType = "SC Wing Wall";

    // Fixture value of the school: the project name, a known value of the model.
    private const string SchoolCanary = "Ecole Marguerite Fictive";

    [Fact]
    public async Task A_gutter_on_one_eave_is_one_element_as_long_as_the_edge_with_the_two_ends_and_the_profile_name()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long gutterType = await FirstTypeAsync(client, "OST_Gutter");
        var cleanup = new List<long>();
        try
        {
            (long roof, double[] min, double[] max) = await FlatRoofAsync(client, level, 200, 300, cleanup);

            (JsonElement response, double z) = await CreateOnEdgeAsync(client, "gutter", roof, gutterType, [max[2], min[2]], 205, 300);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("pieces").GetArrayLength().Should().Be(1);
            JsonElement piece = result.GetProperty("pieces")[0];
            piece.GetProperty("length").GetDouble().Should().BeApproximately(10, LengthTolerance);
            result.GetProperty("length").GetDouble().Should().BeApproximately(10, LengthTolerance);
            piece.GetProperty("edges").GetArrayLength().Should().Be(1);
            JsonElement edge = piece.GetProperty("edges")[0];
            double[][] ends = [Point(edge.GetProperty("start")), Point(edge.GetProperty("end"))];
            ends.Select(e => e[1]).Should().OnlyContain(y => Math.Abs(y - 300) < Tolerance);
            ends.Select(e => e[0]).Order().Should().Equal(200.0, 210.0);
            ends.Select(e => e[2]).Should().OnlyContain(h => Math.Abs(h - z) < Tolerance);
            result.GetProperty("profileName").ValueKind.Should().NotBe(JsonValueKind.Null, "the type of the school has a profile (text, or an alias object below the open level)");
            Log("gutter accepted on the edge at z " + z + " (roof from " + min[2] + " to " + max[2] + ")");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Two_eaves_that_follow_each_other_make_one_gutter_as_long_as_their_sum_and_two_that_do_not_make_two()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long gutterType = await FirstTypeAsync(client, "OST_Gutter");
        var cleanup = new List<long>();
        try
        {
            (long roof, double[] min, double[] max) = await FlatRoofAsync(client, level, 220, 300, cleanup);
            double z = await AcceptedZAsync(client, "gutter", roof, gutterType, [max[2], min[2]], 225, 300);

            // South (10 m) and east (6 m) share the corner (230, 300).
            JsonElement joined = await CallSuccessAsync(client, "create_hosted_sweep", Arguments("gutter", roof, gutterType, P(225, 300, z), P(230, 303, z)));
            cleanup.AddRange(Created(joined));
            JsonElement joinedResult = joined.GetProperty("data").GetProperty("data");
            joinedResult.GetProperty("pieces").GetArrayLength().Should().Be(1, "edges that follow each other make one element");
            joinedResult.GetProperty("pieces")[0].GetProperty("edges").GetArrayLength().Should().Be(2);
            joinedResult.GetProperty("length").GetDouble().Should().BeApproximately(16, LengthTolerance);
            AssertNoWarnings(joined);

            // South and north do not touch.
            JsonElement apart = await CallSuccessAsync(client, "create_hosted_sweep", Arguments("gutter", roof, gutterType, P(225, 300, z), P(225, 306, z)));
            cleanup.AddRange(Created(apart));
            JsonElement apartResult = apart.GetProperty("data").GetProperty("data");
            apartResult.GetProperty("pieces").GetArrayLength().Should().Be(2, "edges that do not touch make one element each");
            apartResult.GetProperty("length").GetDouble().Should().BeApproximately(20, LengthTolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_fascia_follows_an_edge_of_a_roof()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long fasciaType = await FirstTypeAsync(client, "OST_Fascia");
        var cleanup = new List<long>();
        try
        {
            (long roof, double[] min, double[] max) = await FlatRoofAsync(client, level, 240, 300, cleanup);

            (JsonElement response, _) = await CreateOnEdgeAsync(client, "fascia", roof, fasciaType, [max[2], min[2]], 245, 306);
            cleanup.AddRange(Created(response));

            AssertNoWarnings(response);
            response.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(10, LengthTolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_slab_edge_follows_a_straight_edge_and_an_arc_edge_of_a_floor()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long slabEdgeType = await FirstTypeAsync(client, "OST_EdgeSlab");
        var cleanup = new List<long>();
        try
        {
            JsonElement straightFloor = await CallSuccessAsync(client, "create_floor", Floor(level, [[260, 300], [270, 300], [270, 306], [260, 306]], null));
            cleanup.AddRange(Created(straightFloor));
            long floor = cleanup[0];
            (double[] min, double[] max) = await BoxAsync(client, floor);
            (JsonElement straight, double z) = await CreateOnEdgeAsync(client, "slab_edge", floor, slabEdgeType, [max[2], min[2]], 265, 300);
            cleanup.AddRange(Created(straight));
            AssertNoWarnings(straight);
            straight.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(10, LengthTolerance);
            Log("slab edge accepted on the straight edge at z " + z + " (floor from " + min[2] + " to " + max[2] + ")");

            // The first side of the second floor bulges 2 m to the south: a circle of radius (25 + 4) / 4 through the chord of 10 m.
            JsonElement arcFloor = await CallSuccessAsync(client, "create_floor", Floor(level, [[280, 300], [290, 300], [290, 306], [280, 306]], [new Dictionary<string, object?> { ["segment"] = 1, ["through"] = new[] { 285.0, 298.0 } }]));
            cleanup.AddRange(Created(arcFloor));
            long curved = Created(arcFloor)[0];
            (double[] arcMin, double[] arcMax) = await BoxAsync(client, curved);
            (JsonElement arc, _) = await CreateOnEdgeAsync(client, "slab_edge", curved, slabEdgeType, [arcMax[2], arcMin[2]], 285, 298);
            cleanup.AddRange(Created(arc));
            double radius = ((25.0 + 4.0) / 4.0);
            double arcLength = radius * 2 * Math.Asin(5 / radius);
            AssertNoWarnings(arc);
            arc.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(arcLength, LengthTolerance, "the slab edge follows the true arc, not its chord");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Offsets_angle_and_flip_are_read_back_from_revit()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long gutterType = await FirstTypeAsync(client, "OST_Gutter");
        var cleanup = new List<long>();
        try
        {
            (long roof, double[] min, double[] max) = await FlatRoofAsync(client, level, 300, 300, cleanup);
            double z = await AcceptedZAsync(client, "gutter", roof, gutterType, [max[2], min[2]], 305, 300);

            Dictionary<string, object?> arguments = Arguments("gutter", roof, gutterType, P(305, 306, z));
            arguments["horizontalOffset"] = 0.05;
            arguments["verticalOffset"] = -0.02;
            arguments["angle"] = 10;
            arguments["flip"] = true;
            JsonElement response = await CallSuccessAsync(client, "create_hosted_sweep", arguments);
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            string[] notApplied = response.TryGetProperty("warnings", out JsonElement warnings)
                ? [.. warnings.EnumerateArray().Where(w => w.GetProperty("code").GetString() == "value_not_applied").Select(w => w.GetProperty("message").GetString()!)]
                : [];
            Log("offsets: horizontal " + result.GetProperty("horizontalOffset") + ", vertical " + result.GetProperty("verticalOffset") + ", angle " + result.GetProperty("angle") + ", flipped " + result.GetProperty("flipped") + "; not applied: " + string.Join(" | ", notApplied));

            // What Revit holds is what the response says; a value it did not take is a warning, never a silent difference.
            AssertHeldOrReported(result.GetProperty("horizontalOffset").GetDouble(), 0.05, 0.0005, "horizontalOffset", notApplied);
            AssertHeldOrReported(result.GetProperty("verticalOffset").GetDouble(), -0.02, 0.0005, "verticalOffset", notApplied);
            AssertHeldOrReported(result.GetProperty("angle").GetDouble(), 10, 0.01, "angle", notApplied);
            if (!result.GetProperty("flipped").GetBoolean())
            {
                notApplied.Should().Contain(m => m.StartsWith("flip", StringComparison.Ordinal));
            }
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_horizontal_sweep_at_one_metre_is_placed_there_and_a_vertical_one_at_its_distance_from_the_wall_start()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelAsync(client);
        long sweepType = await FirstTypeAsync(client, "OST_Cornices");
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, await WallTypeAsync(client), level, [[400, 300], [406, 300]], 3.0))[0];
            cleanup.Add(wall);

            Dictionary<string, object?> horizontal = WallArguments("wall_sweep", wall, sweepType);
            horizontal["elevation"] = 1.0;
            JsonElement response = await CallSuccessAsync(client, "create_hosted_sweep", horizontal);
            cleanup.AddRange(Created(response));
            AssertNoWarnings(response);
            JsonElement result = response.GetProperty("data").GetProperty("data");
            result.GetProperty("length").GetDouble().Should().BeApproximately(6, 0.1);
            (double[] min, double[] max) = await BoxAsync(client, Created(response)[0]);
            ((min[2] + max[2]) / 2).Should().BeApproximately(elevation + 1.0, 0.6, "the sweep is one metre above the wall base");
            (max[0] - min[0]).Should().BeApproximately(6, 0.2, "it runs along the wall");

            Dictionary<string, object?> vertical = WallArguments("wall_sweep", wall, sweepType);
            vertical["vertical"] = true;
            vertical["distance"] = 2.0;
            JsonElement verticalResponse = await CallSuccessAsync(client, "create_hosted_sweep", vertical);
            cleanup.AddRange(Created(verticalResponse));
            AssertNoWarnings(verticalResponse);
            (double[] vMin, double[] vMax) = await BoxAsync(client, Created(verticalResponse)[0]);
            ((vMin[0] + vMax[0]) / 2).Should().BeApproximately(402, 0.3, "the sweep stands 2 m from the wall start");
            (vMax[2] - vMin[2]).Should().BeApproximately(3, 0.2, "and runs the height of the wall");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_vertical_reveal_is_created_with_the_length_of_the_wall_height()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long revealType = await FirstTypeAsync(client, "OST_Reveals");
        var cleanup = new List<long>();
        try
        {
            long wall = (await CreateWallsAsync(client, await WallTypeAsync(client), level, [[420, 300], [426, 300]], 3.0))[0];
            cleanup.Add(wall);

            Dictionary<string, object?> arguments = WallArguments("reveal", wall, revealType);
            arguments["vertical"] = true;
            arguments["distance"] = 2.5;
            JsonElement response = await CallSuccessAsync(client, "create_hosted_sweep", arguments);
            cleanup.AddRange(Created(response));

            AssertNoWarnings(response);
            response.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(3, 0.1);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task The_valley_of_a_butterfly_roof_is_tried_and_the_answer_of_revit_is_written_to_the_log()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long gutterType = await FirstTypeAsync(client, "OST_Gutter");
        var cleanup = new List<long>();
        try
        {
            // The butterfly of the school facts, along the line (440, 300) to (440, 312), 16 m to the west: eaves at y = 300 and 312, valley at y = 306.
            JsonElement roofResponse = await CallSuccessAsync(client, "create_roof", new Dictionary<string, object?>
            {
                ["kind"] = "extrusion",
                ["profile"] = new[] { new[] { 0.0, 4.5 }, new[] { 6.0, 4.5 - 0.843245 }, new[] { 12.0, 4.5 } },
                ["line"] = new[] { new[] { 440.0, 300.0 }, new[] { 440.0, 312.0 } },
                ["start"] = 0.0,
                ["end"] = 16.0,
                ["levelId"] = level,
                ["idempotencyKey"] = NewKey("butterfly"),
            });
            cleanup.AddRange(Created(roofResponse));
            long roof = cleanup[0];
            JsonElement top = roofResponse.GetProperty("data").GetProperty("data").GetProperty("topFaces");
            double valley = top.EnumerateArray().Min(f => f.GetProperty("zMin").GetDouble());

            // The eave edge is the usual one: it must be accepted.
            (double[] roofMin, double[] roofMax) = await BoxAsync(client, roof);
            (JsonElement eave, _) = await CreateOnEdgeAsync(client, "gutter", roof, gutterType, [roofMax[2], roofMin[2]], 432, 300);
            cleanup.AddRange(Created(eave));
            eave.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(16, LengthTolerance);

            // The valley: Revit's answer is the finding. A gutter along it is one element of 16 m; a refusal carries a hint and creates nothing.
            long before = await CountAsync(client, "OST_Gutter");
            CallToolResult answer = await client.CallToolRoutedAsync(
                "create_hosted_sweep",
                Arguments("gutter", roof, gutterType, P(432, 306, valley)),
                cancellationToken: TestContext.Current.CancellationToken);
            string text = answer.Content.OfType<TextContentBlock>().Single().Text;
            if (answer.IsError == true)
            {
                Log("VALLEY: Revit refuses a gutter on the valley edge: " + text);
                using JsonDocument failure = JsonDocument.Parse(text);
                failure.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_arguments");
                failure.RootElement.GetProperty("error").GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace();
                (await CountAsync(client, "OST_Gutter")).Should().Be(before, "a refused write creates nothing");
            }
            else
            {
                using JsonDocument created = JsonDocument.Parse(text);
                cleanup.AddRange(Created(created.RootElement));
                Log("VALLEY: Revit accepts a gutter on the valley edge: " + created.RootElement.GetProperty("data").GetProperty("data").GetProperty("length").GetRawText() + " m");
                created.RootElement.GetProperty("data").GetProperty("data").GetProperty("pieces").GetArrayLength().Should().Be(1);
                created.RootElement.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(16, LengthTolerance);
            }
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Each_refusal_comes_before_revit_with_its_hint_and_a_point_far_from_any_edge_lists_the_closest_ones()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long gutterType = await FirstTypeAsync(client, "OST_Gutter");
        var cleanup = new List<long>();
        try
        {
            (long roof, double[] min, double[] max) = await FlatRoofAsync(client, level, 460, 300, cleanup);
            long gutters = await CountAsync(client, "OST_Gutter");
            double z = max[2];

            // 3 m from every edge: nothing within 0.3 m.
            CallToolResult far = await client.CallToolRoutedAsync("create_hosted_sweep", Arguments("gutter", roof, gutterType, P(465, 303, z)), cancellationToken: TestContext.Current.CancellationToken);
            far.IsError.Should().BeTrue();
            string text = far.Content.OfType<TextContentBlock>().Single().Text;
            text.Should().Contain("closest1").And.Contain("closest2").And.Contain("closest3");
            using (JsonDocument failure = JsonDocument.Parse(text))
            {
                failure.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_arguments");
            }

            (string Name, Dictionary<string, object?> Arguments)[] cases =
            [
                ("an unknown kind", Arguments("downpipe", roof, gutterType, P(465, 300, z))),
                ("no edge", With(Arguments("gutter", roof, gutterType, P(465, 300, z)), "edges", Array.Empty<object>())),
                ("edges for a wall kind", Arguments("wall_sweep", roof, gutterType, P(465, 300, z))),
                ("a wall kind on a roof", With(WallArguments("wall_sweep", roof, gutterType), "elevation", 1.0)),
                ("a slab edge on a roof", Arguments("slab_edge", roof, gutterType, P(465, 300, z))),
                ("a gutter type for a fascia", Arguments("fascia", roof, gutterType, P(465, 300, z))),
                ("a point of two numbers", With(Arguments("gutter", roof, gutterType, P(465, 300, z)), "edges", new[] { new Dictionary<string, object?> { ["near"] = new[] { 465.0, 300.0 } } })),
                ("a host that is no roof", Arguments("gutter", level, gutterType, P(465, 300, z))),
            ];
            foreach ((string name, Dictionary<string, object?> arguments) in cases)
            {
                await RearmCircuitBreakerAsync();
                CallToolResult result = await client.CallToolRoutedAsync("create_hosted_sweep", arguments, cancellationToken: TestContext.Current.CancellationToken);
                result.IsError.Should().BeTrue(name);
                using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
                JsonElement error = document.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be("invalid_arguments", name);
                error.GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace(name);
            }

            (await CountAsync(client, "OST_Gutter")).Should().Be(gutters, "a refusal creates nothing");
            _ = min;
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_dry_run_creates_nothing_and_undo_removes_the_gutter()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long gutterType = await FirstTypeAsync(client, "OST_Gutter");
        var cleanup = new List<long>();
        try
        {
            (long roof, double[] min, double[] max) = await FlatRoofAsync(client, level, 480, 300, cleanup);
            double z = await AcceptedZAsync(client, "gutter", roof, gutterType, [max[2], min[2]], 485, 300);
            long gutters = await CountAsync(client, "OST_Gutter");

            Dictionary<string, object?> dry = Arguments("gutter", roof, gutterType, P(485, 306, z));
            dry["dryRun"] = true;
            JsonElement preview = await CallSuccessAsync(client, "create_hosted_sweep", dry);
            preview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            preview.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(10, LengthTolerance, "the preview reads Revit before it rolls back");
            (await CountAsync(client, "OST_Gutter")).Should().Be(gutters, "a dry run is rolled back");

            JsonElement real = await CallSuccessAsync(client, "create_hosted_sweep", Arguments("gutter", roof, gutterType, P(485, 306, z)));
            cleanup.AddRange(Created(real));
            (await CountAsync(client, "OST_Gutter")).Should().Be(gutters + 1);

            string callId = real.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
            cleanup.Remove(Created(real)[0]);

            (await CountAsync(client, "OST_Gutter")).Should().Be(gutters, "undo removes the gutter");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_known_value_in_the_name_of_a_type_never_comes_back_unmasked_below_the_open_level()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await LowestLevelAsync(client);
        long gutterType = await FirstTypeAsync(client, "OST_Gutter");
        var cleanup = new List<long>();
        long? canaryType = null;
        try
        {
            JsonElement duplicate = await CallSuccessAsync(client, "manage_types", new Dictionary<string, object?>
            {
                ["operation"] = "duplicate",
                ["typeId"] = gutterType,
                ["newName"] = SchoolCanary + " Gutter",
                ["idempotencyKey"] = NewKey("canary-type"),
            });
            canaryType = Created(duplicate).FirstOrDefault();
            Assert.SkipUnless(canaryType is > 0, "Requires BIMproxy-Test-School.rvt (its project name is the canary).");
            (long roof, double[] min, double[] max) = await FlatRoofAsync(client, level, 500, 300, cleanup);
            double z = await AcceptedZAsync(client, "gutter", roof, canaryType!.Value, [max[2], min[2]], 505, 300);

            JsonElement response = await CallSuccessAsync(client, "create_hosted_sweep", Arguments("gutter", roof, canaryType.Value, P(505, 306, z)));
            cleanup.AddRange(Created(response));

            string privacy = response.GetProperty("privacy").GetString()!;
            Assert.SkipUnless(privacy != "open", "The privacy level of this Revit session is Open: type names are not masked.");
            response.GetRawText().Should().NotContain("Marguerite").And.NotContain("Fictive", "at " + privacy + " a known value of the model is replaced in the type and profile names");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
            if (canaryType is > 0)
            {
                _ = await client.CallToolRoutedAsync(
                    "manage_types",
                    new Dictionary<string, object?> { ["operation"] = "delete", ["typeIds"] = new[] { canaryType.Value }, ["confirm"] = true, ["idempotencyKey"] = NewKey("canary-type-delete") },
                    cancellationToken: TestContext.Current.CancellationToken);
            }
        }
    }

    private static void AssertHeldOrReported(double held, double asked, double tolerance, string name, string[] notApplied)
    {
        if (Math.Abs(held - asked) > tolerance)
        {
            notApplied.Should().Contain(m => m.StartsWith(name, StringComparison.Ordinal), name + " differs from the request, so the response must say so");
        }
    }

    // Tries the heights in turn: the first edge Revit accepts for the kind is the answer to "which edge", written to the log.
    private static async Task<(JsonElement Response, double Z)> CreateOnEdgeAsync(McpClient client, string kind, long host, long type, double[] heights, double x, double y)
    {
        var refusals = new List<string>();
        foreach (double z in heights)
        {
            CallToolResult result = await client.CallToolRoutedAsync("create_hosted_sweep", Arguments(kind, host, type, P(x, y, z)), cancellationToken: TestContext.Current.CancellationToken);
            string text = result.Content.OfType<TextContentBlock>().Single().Text;
            if (result.IsError != true)
            {
                using JsonDocument document = JsonDocument.Parse(text);
                return (document.RootElement.Clone(), z);
            }

            refusals.Add("z " + z + ": " + text);
        }

        Log("Revit refused every height for a " + kind + ": " + string.Join(" | ", refusals));
        throw new InvalidOperationException("No edge at (" + x + ", " + y + ") accepted for a " + kind + ": " + string.Join(" | ", refusals));
    }

    // The height of the edge Revit accepted; the sweep made while looking is removed again.
    private static async Task<double> AcceptedZAsync(McpClient client, string kind, long host, long type, double[] heights, double x, double y)
    {
        (JsonElement response, double z) = await CreateOnEdgeAsync(client, kind, host, type, heights, x, y);
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
        {
            ["callId"] = response.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!,
            ["idempotencyKey"] = NewKey("probe-undo"),
        });
        return z;
    }

    private static Dictionary<string, object?> Arguments(string kind, long host, long type, params double[][] near) =>
        new()
        {
            ["kind"] = kind,
            ["hostId"] = host,
            ["typeId"] = type,
            ["edges"] = near.Select(n => new Dictionary<string, object?> { ["near"] = n }).ToArray(),
            ["idempotencyKey"] = NewKey("sweep"),
        };

    private static Dictionary<string, object?> WallArguments(string kind, long host, long type) =>
        new()
        {
            ["kind"] = kind,
            ["hostId"] = host,
            ["typeId"] = type,
            ["idempotencyKey"] = NewKey("sweep"),
        };

    private static Dictionary<string, object?> Floor(long level, double[][] outline, Dictionary<string, object?>[]? arcs)
    {
        var arguments = new Dictionary<string, object?> { ["levelId"] = level, ["outline"] = outline, ["idempotencyKey"] = NewKey("floor") };
        if (arcs is not null)
        {
            arguments["arcs"] = arcs;
        }

        return arguments;
    }

    private static Dictionary<string, object?> With(Dictionary<string, object?> arguments, string name, object? value)
    {
        arguments[name] = value;
        return arguments;
    }

    // A flat roof of 10 m (x) by 6 m (y) with its south-west corner at (x, y); its box gives the heights of its edges.
    private static async Task<(long Roof, double[] Min, double[] Max)> FlatRoofAsync(McpClient client, long level, double x, double y, List<long> cleanup)
    {
        JsonElement response = await CallSuccessAsync(client, "create_roof", new Dictionary<string, object?>
        {
            ["levelId"] = level,
            ["outline"] = new[] { new[] { x, y }, new[] { x + 10, y }, new[] { x + 10, y + 6 }, new[] { x, y + 6 } },
            ["idempotencyKey"] = NewKey("roof"),
        });
        List<long> created = Created(response);
        cleanup.AddRange(created);
        (double[] min, double[] max) = await BoxAsync(client, created[0]);
        return (created[0], min, max);
    }

    private static async Task<(double[] Min, double[] Max)> BoxAsync(McpClient client, long id)
    {
        JsonElement box = (await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?> { ["ids"] = new[] { id } }))
            .GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box");
        static double[] Read(JsonElement p) => [p.GetProperty("x").GetDouble(), p.GetProperty("y").GetDouble(), p.GetProperty("z").GetDouble()];
        return (Read(box.GetProperty("min")), Read(box.GetProperty("max")));
    }

    private static double[] P(double x, double y, double z) => [x, y, z];

    private static double[] Point(JsonElement array) => [.. array.EnumerateArray().Select(v => v.GetDouble())];

    private static void AssertNoWarnings(JsonElement response)
    {
        if (response.TryGetProperty("warnings", out JsonElement warnings))
        {
            // modelVersion is left out by these calls on purpose.
            warnings.EnumerateArray().Where(w => w.GetProperty("code").GetString() != "model_version_not_checked" && !(w.TryGetProperty("failureName", out JsonElement failure) && failure.GetString() == "ColumnInsideWallFailures.ColumnInsideWall")).Should().BeEmpty("the creation raises no warning: " + warnings.GetRawText());
        }
    }

    private static async Task<long> CountAsync(McpClient client, string category)
    {
        JsonElement found = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { category }, ["limit"] = 1, ["fields"] = Array.Empty<string>() });
        return found.GetProperty("data").GetProperty("totalCount").GetInt64();
    }

    // The first type of a category, found by category and never by name; the test is skipped when the model has none.
    private static async Task<long> FirstTypeAsync(McpClient client, string category)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = category, ["limit"] = 1 });
        JsonElement items = types.GetProperty("data").GetProperty("items");
        Assert.SkipUnless(items.GetArrayLength() > 0, "Requires BIMproxy-Test-School.rvt (a type of " + category + ").");
        return items[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    // A basic wall type of the school, by its fixture name (the first wall type may be a curtain wall).
    private static async Task<long> WallTypeAsync(McpClient client)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Walls", ["limit"] = 200 });
        JsonElement? found = types.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(t => t.GetProperty("name").GetString() == WingWallType);
        Assert.SkipUnless(found is { ValueKind: JsonValueKind.Object }, "Requires BIMproxy-Test-School.rvt (type " + WingWallType + ").");
        return found!.Value.GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<(long Level, double Elevation)> LowestLevelAsync(McpClient client)
    {
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        (long id, double elevation) = levels.Values.OrderBy(l => l.Elevation).First();
        Assert.SkipUnless(levels.Count > 0, "Requires BIMproxy-Test-School.rvt.");
        return (id, elevation);
    }
}
