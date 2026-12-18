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
/// Revit 2027: <c>manage_toposolid</c> on <c>BIMproxy-Test-Levels.rvt</c> and <c>BIMproxy-Test-School.rvt</c>. The toposolids of
/// these tests are drawn 700 m or more from the model and removed at the end; the levels are found by elevation and the types
/// by their category, never by a Revit name. Elevations, areas and offsets are read from Revit by the tool and compared here.
/// </summary>
public sealed class ToposolidsInRevitTests
{
    private const double Tolerance = 0.002;
    private const double AreaTolerance = 0.2;

    [Fact]
    public async Task A_sloped_toposolid_from_four_points_gives_its_area_and_the_elevations_of_its_top()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelAsync(client);
        await RequireToposolidTypeAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement response = await CallSuccessAsync(client, "manage_toposolid", Create(level, Rect(700, 300, 710, 308), Corners(700, 300, 710, 308, elevation + 2.0, elevation + 2.4)));
            cleanup.AddRange(Created(response));

            JsonElement result = response.GetProperty("data").GetProperty("data");
            AssertNoWarnings(response);
            result.GetProperty("operation").GetString().Should().Be("create");
            result.GetProperty("area").GetDouble().Should().BeApproximately(80, AreaTolerance);
            result.GetProperty("zMin").GetDouble().Should().BeApproximately(elevation + 2.0, Tolerance);
            result.GetProperty("zMax").GetDouble().Should().BeApproximately(elevation + 2.4, Tolerance);
            result.GetProperty("level").GetProperty("id").GetInt64().Should().Be(level);
            (await ToposolidCountAsync(client)).Should().BeGreaterThan(0);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Set_points_replaces_the_inner_points_and_the_new_elevations_are_read_back()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelAsync(client);
        await RequireToposolidTypeAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement created = await CallSuccessAsync(client, "manage_toposolid", Create(level, Rect(700, 320, 712, 330), Corners(700, 320, 712, 330, elevation + 1.0, elevation + 1.0)));
            cleanup.AddRange(Created(created));
            long id = cleanup[0];

            // A peak in the middle of the flat top.
            double[][] withPeak = [.. Corners(700, 320, 712, 330, elevation + 1.0, elevation + 1.0), [706, 325, elevation + 2.0]];
            JsonElement peak = await CallSuccessAsync(client, "manage_toposolid", SetPoints(id, withPeak));
            AssertNoWarnings(peak);
            JsonElement peakResult = peak.GetProperty("data").GetProperty("data");
            peakResult.GetProperty("zMax").GetDouble().Should().BeApproximately(elevation + 2.0, Tolerance);
            peakResult.GetProperty("zMin").GetDouble().Should().BeApproximately(elevation + 1.0, Tolerance);

            // Another inner point and a tilt: the peak is gone, the corners follow the request.
            double[][] tilted = [[700, 320, elevation + 1.0], [712, 320, elevation + 1.6], [712, 330, elevation + 1.6], [700, 330, elevation + 1.0], [704, 324, elevation + 1.2]];
            JsonElement second = await CallSuccessAsync(client, "manage_toposolid", SetPoints(id, tilted));
            AssertNoWarnings(second);
            JsonElement secondResult = second.GetProperty("data").GetProperty("data");
            secondResult.GetProperty("zMax").GetDouble().Should().BeApproximately(elevation + 1.6, Tolerance, "the first peak was an inner point: it was replaced");
            secondResult.GetProperty("zMin").GetDouble().Should().BeApproximately(elevation + 1.0, Tolerance);

            // Undo brings the peak back: the toposolid no longer fits under the tilted top (1.6 m above the level), it did before.
            (await InsideCountAsync(client, elevation + 1.8)).Should().Be(1);
            second.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = CallId(second), ["idempotencyKey"] = NewKey("undo-points") });
            (await InsideCountAsync(client, elevation + 1.8)).Should().Be(0, "the peak at 2.0 m is back");
            (await InsideCountAsync(client, elevation + 2.05)).Should().Be(1);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Two_sub_divisions_side_by_side_keep_their_offsets_and_a_third_that_overlaps_is_refused_before_revit()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelAsync(client);
        await RequireToposolidTypeAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement host = await CallSuccessAsync(client, "manage_toposolid", Create(level, Rect(800, 300, 820, 310), Corners(800, 300, 820, 310, elevation + 1.0, elevation + 1.0)));
            long hostId = Created(host)[0];
            cleanup.Add(hostId);

            JsonElement west = await CallSuccessAsync(client, "manage_toposolid", SubDivide(hostId, Rect(800, 300, 810, 310), 0.05));
            long westId = Created(west)[0];
            cleanup.Add(westId);
            JsonElement east = await CallSuccessAsync(client, "manage_toposolid", SubDivide(hostId, Rect(810, 300, 820, 310), 0.15));
            long eastId = Created(east)[0];
            cleanup.Add(eastId);

            foreach ((JsonElement response, double offset) in new[] { (west, 0.05), (east, 0.15) })
            {
                AssertNoWarnings(response);
                JsonElement result = response.GetProperty("data").GetProperty("data");
                result.GetProperty("operation").GetString().Should().Be("sub_divide");
                result.GetProperty("heightOffset").GetDouble().Should().BeApproximately(offset, Tolerance);
                result.GetProperty("host").GetProperty("id").GetInt64().Should().Be(hostId);
                result.GetProperty("area").GetDouble().Should().BeApproximately(100, AreaTolerance);
            }

            long before = await ToposolidCountAsync(client);
            JsonElement failure = await FailAsync(client, "manage_toposolid", SubDivide(hostId, Rect(805, 302, 815, 308), 0.1));
            failure.GetProperty("code").GetString().Should().Be("invalid_arguments");
            string message = failure.GetProperty("message").GetString()!;
            message.Should().Contain(Invariant(westId), "the refusal names the sub-division it overlaps");
            (await ToposolidCountAsync(client)).Should().Be(before, "a refusal creates nothing");

            JsonElement outside = await FailAsync(client, "manage_toposolid", SubDivide(hostId, Rect(815, 305, 825, 315), 0.1));
            outside.GetProperty("code").GetString().Should().Be("invalid_arguments");
            outside.GetProperty("message").GetString().Should().Contain("outside the host");
            (await ToposolidCountAsync(client)).Should().Be(before);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_sub_division_with_an_arc_edge_is_checked_against_the_arc_of_its_neighbour()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelAsync(client);
        await RequireToposolidTypeAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement host = await CallSuccessAsync(client, "manage_toposolid", Create(level, Rect(900, 300, 920, 310), Corners(900, 300, 920, 310, elevation + 1.0, elevation + 1.0)));
            long hostId = Created(host)[0];
            cleanup.Add(hostId);

            // A D whose east side is a half circle of radius 5 centred on (910, 305).
            Dictionary<string, object?> round = SubDivide(hostId, Rect(900, 300, 910, 310), 0.1);
            round["arcs"] = new[] { new Dictionary<string, object?> { ["segment"] = 2, ["through"] = new[] { 915.0, 305.0 } } };
            JsonElement first = await CallSuccessAsync(client, "manage_toposolid", round);
            long firstId = Created(first)[0];
            cleanup.Add(firstId);
            first.GetProperty("data").GetProperty("data").GetProperty("area").GetDouble().Should().BeApproximately(100 + (Math.PI * 25 / 2), AreaTolerance * 2);

            // The rest of the host on the other side of the arc shares the arc with the first one: it touches, it does not overlap.
            Dictionary<string, object?> rest = SubDivide(hostId, [[910, 300], [920, 300], [920, 310], [910, 310]], 0.0);
            rest["arcs"] = new[] { new Dictionary<string, object?> { ["segment"] = 4, ["through"] = new[] { 915.0, 305.0 } } };
            JsonElement second = await CallSuccessAsync(client, "manage_toposolid", rest);
            long secondId = Created(second)[0];
            cleanup.Add(secondId);
            AssertNoWarnings(second);
            second.GetProperty("data").GetProperty("data").GetProperty("area").GetDouble().Should().BeApproximately(100 - (Math.PI * 25 / 2), AreaTolerance * 2);

            // A rectangle across the arc does overlap both.
            JsonElement refused = await FailAsync(client, "manage_toposolid", SubDivide(hostId, Rect(912, 302, 918, 308), 0.1));
            string message = refused.GetProperty("message").GetString()!;
            (message.Contains(Invariant(firstId), StringComparison.Ordinal) || message.Contains(Invariant(secondId), StringComparison.Ordinal)).Should().BeTrue("the refusal names a sub-division it overlaps: " + message);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Each_refusal_comes_before_revit_and_creates_nothing()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelAsync(client);
        await RequireToposolidTypeAsync(client);
        var cleanup = new List<long>();
        try
        {
            JsonElement host = await CallSuccessAsync(client, "manage_toposolid", Create(level, Rect(1000, 300, 1010, 310), Corners(1000, 300, 1010, 310, elevation + 1.0, elevation + 1.0)));
            long hostId = Created(host)[0];
            cleanup.Add(hostId);
            JsonElement sub = await CallSuccessAsync(client, "manage_toposolid", SubDivide(hostId, Rect(1000, 300, 1005, 310), 0.1));
            long subId = Created(sub)[0];
            cleanup.Add(subId);
            long before = await ToposolidCountAsync(client);

            double[][] corners = Corners(1100, 300, 1110, 308, elevation + 1.0, elevation + 1.0);
            (string Name, Dictionary<string, object?> Arguments, string Contains)[] cases =
            [
                ("a point outside the outline", Create(level, Rect(1100, 300, 1110, 308), [.. corners, [1120, 304, elevation + 1.0]]), "points[4]"),
                ("two points at the same place", Create(level, Rect(1100, 300, 1110, 308), [.. corners, [1100, 300, elevation + 3.0]]), "same place"),
                ("two points", Create(level, Rect(1100, 300, 1110, 308), [[1100, 300, 1.0], [1110, 300, 1.0]]), "points"),
                ("a point of two values", Create(level, Rect(1100, 300, 1110, 308), [[1100, 300], [1110, 300, 1.0], [1110, 308, 1.0]]), "points[0]"),
                ("create without points", new() { ["operation"] = "create", ["outline"] = Rect(1100, 300, 1110, 308), ["levelId"] = level }, "'points' is required"),
                ("create with a hostId", new(Create(level, Rect(1100, 300, 1110, 308), corners)) { ["hostId"] = hostId }, "'hostId' does not belong"),
                ("set_points on a sub-division", SetPoints(subId, Corners(1000, 300, 1005, 310, elevation + 1.0, elevation + 1.0)), "sub-division"),
                ("set_points with a point outside", SetPoints(hostId, [[1000, 300, 1.0], [1010, 300, 1.0], [1005, 330, 1.0]]), "points[2]"),
                ("sub_divide a sub-division", SubDivide(subId, Rect(1000, 300, 1003, 303), 0), "already a sub-division"),
                ("an outline crossing itself", SubDivide(hostId, [[1006, 300], [1009, 310], [1009, 300], [1006, 310]], 0), "crosses itself"),
                ("a material that is not one", new(SubDivide(hostId, Rect(1006, 300, 1009, 303), 0)) { ["materialId"] = hostId }, "materialId"),
                ("an unknown type", new(SubDivide(hostId, Rect(1006, 300, 1009, 303), 0)) { ["typeId"] = hostId }, "typeId"),
            ];

            foreach ((string name, Dictionary<string, object?> arguments, string contains) in cases)
            {
                JsonElement failure = await FailAsync(client, "manage_toposolid", arguments);
                failure.GetProperty("code").GetString().Should().Be("invalid_arguments", name);
                failure.GetProperty("message").GetString().Should().Contain(contains, name);
                failure.GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace(name);
            }

            (await ToposolidCountAsync(client)).Should().Be(before, "a refusal creates nothing");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_dry_run_leaves_nothing_and_undo_removes_a_toposolid_and_a_sub_division()
    {
        await using McpClient client = await StartServerAsync();
        (long level, double elevation) = await LowestLevelAsync(client);
        await RequireToposolidTypeAsync(client);
        long before = await ToposolidCountAsync(client);
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> dry = Create(level, Rect(1200, 300, 1210, 308), Corners(1200, 300, 1210, 308, elevation + 1.0, elevation + 1.5));
            dry["dryRun"] = true;
            JsonElement preview = await CallSuccessAsync(client, "manage_toposolid", dry);
            preview.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            preview.GetProperty("data").GetProperty("data").GetProperty("zMax").GetDouble().Should().BeApproximately(elevation + 1.5, Tolerance);
            (await ToposolidCountAsync(client)).Should().Be(before, "a dry run is rolled back");

            JsonElement real = await CallSuccessAsync(client, "manage_toposolid", Create(level, Rect(1200, 300, 1210, 308), Corners(1200, 300, 1210, 308, elevation + 1.0, elevation + 1.5)));
            long hostId = Created(real)[0];
            cleanup.Add(hostId);
            (await ToposolidCountAsync(client)).Should().Be(before + 1);

            Dictionary<string, object?> dryDivision = SubDivide(hostId, Rect(1200, 300, 1205, 308), 0.1);
            dryDivision["dryRun"] = true;
            _ = await CallSuccessAsync(client, "manage_toposolid", dryDivision);
            (await ToposolidCountAsync(client)).Should().Be(before + 1, "a dry run of a sub-division leaves nothing");

            JsonElement division = await CallSuccessAsync(client, "manage_toposolid", SubDivide(hostId, Rect(1200, 300, 1205, 308), 0.1));
            // The sub-division is not counted with the toposolids of the category: it is found by its id.
            long divisionId = Created(division)[0];
            (await ExistsAsync(client, divisionId)).Should().BeTrue("the sub-division was made");
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = CallId(division), ["idempotencyKey"] = NewKey("undo-division") });
            (await ExistsAsync(client, divisionId)).Should().BeFalse("undo removes the sub-division");
            (await ToposolidCountAsync(client)).Should().Be(before + 1);

            // The outline is free again once the sub-division is gone.
            JsonElement again = await CallSuccessAsync(client, "manage_toposolid", SubDivide(hostId, Rect(1200, 300, 1205, 308), 0.1));
            cleanup.AddRange(Created(again));

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = CallId(again), ["idempotencyKey"] = NewKey("undo-again") });
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = CallId(real), ["idempotencyKey"] = NewKey("undo-host") });
            cleanup.Clear();
            (await ToposolidCountAsync(client)).Should().Be(before, "undo removes the toposolid");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task The_school_forecourt_and_planting_strip_are_two_sub_divisions_of_the_terrain_without_warning()
    {
        await using McpClient client = await StartServerAsync();
        long paving = await SchoolTypeAsync(client, "SC Paving");
        long planting = await SchoolTypeAsync(client, "SC Planting");
        JsonElement terrain = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Toposolid" }, ["limit"] = 5, ["fields"] = Array.Empty<string>() });
        JsonElement[] items = [.. terrain.GetProperty("data").GetProperty("items").EnumerateArray()];
        Assert.SkipUnless(items.Length == 1, "Requires the untouched BIMproxy-Test-School.rvt (one toposolid).");
        long hostId = items[0].GetProperty("element").GetProperty("id").GetInt64();
        var cleanup = new List<long>();
        try
        {
            Dictionary<string, object?> forecourt = SubDivide(hostId, Rect(24, -8, 48, -2), 0.05);
            forecourt["typeId"] = paving;
            JsonElement first = await CallSuccessAsync(client, "manage_toposolid", forecourt);
            cleanup.AddRange(Created(first));
            Dictionary<string, object?> strip = SubDivide(hostId, Rect(48, -8, 54, 20), 0.15);
            strip["typeId"] = planting;
            JsonElement second = await CallSuccessAsync(client, "manage_toposolid", strip);
            cleanup.AddRange(Created(second));

            AssertNoWarnings(first);
            AssertNoWarnings(second);
            first.GetProperty("data").GetProperty("data").GetProperty("area").GetDouble().Should().BeApproximately(144, 144 * 0.01);
            second.GetProperty("data").GetProperty("data").GetProperty("area").GetDouble().Should().BeApproximately(168, 168 * 0.01);
            first.GetProperty("data").GetProperty("data").GetProperty("heightOffset").GetDouble().Should().BeApproximately(0.05, Tolerance);
            second.GetProperty("data").GetProperty("data").GetProperty("heightOffset").GetDouble().Should().BeApproximately(0.15, Tolerance);

            JsonElement warnings = await CallSuccessAsync(client, "qa_check", new Dictionary<string, object?>
            {
                ["check"] = "warnings",
                ["limit"] = 1,
                ["box"] = new Dictionary<string, object?> { ["min"] = new[] { 23.0, -9.0, -5.0 }, ["max"] = new[] { 55.0, 21.0, 10.0 } },
            });
            warnings.GetProperty("data").GetProperty("count").GetInt32().Should().Be(0, "no warning in the zone of the sub-divisions");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    private static Dictionary<string, object?> Create(long level, double[][] outline, double[][] points) => new()
    {
        ["operation"] = "create",
        ["levelId"] = level,
        ["outline"] = outline,
        ["points"] = points,
        ["idempotencyKey"] = NewKey("topo-create"),
    };

    private static Dictionary<string, object?> SetPoints(long id, double[][] points) => new()
    {
        ["operation"] = "set_points",
        ["id"] = id,
        ["points"] = points,
        ["idempotencyKey"] = NewKey("topo-points"),
    };

    private static Dictionary<string, object?> SubDivide(long hostId, double[][] outline, double heightOffset) => new()
    {
        ["operation"] = "sub_divide",
        ["hostId"] = hostId,
        ["outline"] = outline,
        ["heightOffset"] = heightOffset,
        ["idempotencyKey"] = NewKey("topo-sub"),
    };

    private static double[][] Rect(double x0, double y0, double x1, double y1) => [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];

    // The four corners of the rectangle, rising from zWest (x0 side) to zEast (x1 side).
    private static double[][] Corners(double x0, double y0, double x1, double y1, double zWest, double zEast) =>
        [[x0, y0, zWest], [x1, y0, zEast], [x1, y1, zEast], [x0, y1, zWest]];

    private static string CallId(JsonElement response) => response.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static void AssertNoWarnings(JsonElement response)
    {
        if (response.TryGetProperty("warnings", out JsonElement warnings))
        {
            // modelVersion is left out by these calls on purpose.
            warnings.EnumerateArray().Where(w => w.GetProperty("code").GetString() != "model_version_not_checked").Should().BeEmpty("the write raises no warning: " + warnings.GetRawText());
        }
    }

    private static async Task<JsonElement> FailAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        await RearmCircuitBreakerAsync();
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        result.IsError.Should().BeTrue("the call must be refused");
        using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        return document.RootElement.GetProperty("error").Clone();
    }

    // Toposolids of the zone of the test whose whole extent lies under the given elevation (project frame, metres).
    private static async Task<long> InsideCountAsync(McpClient client, double top)
    {
        JsonElement found = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Toposolid" },
            ["limit"] = 1,
            ["fields"] = Array.Empty<string>(),
            ["boundingBox"] = new Dictionary<string, object?> { ["min"] = new[] { 690.0, 310.0, -100.0 }, ["max"] = new[] { 720.0, 340.0, top }, ["mode"] = "inside" },
        });
        return found.GetProperty("data").GetProperty("totalCount").GetInt64();
    }

    private static async Task<bool> ExistsAsync(McpClient client, long id)
    {
        JsonElement found = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { id } });
        return found.GetProperty("data").GetProperty("elements").GetArrayLength() == 1;
    }

    private static async Task<long> ToposolidCountAsync(McpClient client)
    {
        JsonElement all = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Toposolid" }, ["limit"] = 1, ["fields"] = Array.Empty<string>() });
        return all.GetProperty("data").GetProperty("totalCount").GetInt64();
    }

    private static async Task RequireToposolidTypeAsync(McpClient client)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Toposolid", ["limit"] = 1 });
        Assert.SkipUnless(types.GetProperty("data").GetProperty("items").GetArrayLength() > 0, "Requires a toposolid type in the model.");
    }

    private static async Task<long> SchoolTypeAsync(McpClient client, string name)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Toposolid", ["limit"] = 200 });
        JsonElement? found = types.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(t => t.GetProperty("name").GetString() == name);
        Assert.SkipUnless(found is { ValueKind: JsonValueKind.Object }, "Requires BIMproxy-Test-School.rvt (type " + name + ").");
        return found!.Value.GetProperty("element").GetProperty("id").GetInt64();
    }

    // The lowest level of the model, found by elevation: its id and its elevation in metres.
    private static async Task<(long Id, double Elevation)> LowestLevelAsync(McpClient client)
    {
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        return levels.Values.OrderBy(l => l.Elevation).First();
    }
}
