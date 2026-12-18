// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Verification probes of ADR 0031 in Revit 2027, on <c>BIMproxy-Test-Building.rvt</c>. Each test builds its
/// situation with BIMproxy write tools far from the building (x from 100 m), runs the probes in Revit on the ids of the
/// write through the Debug-only hook <c>bimproxy/dev/verification</c>, asserts the facts and deletes what it created.
/// </summary>
public sealed class VerificationProbesInRevitTests
{
    private const string L00 = "B L00";
    private const string L01 = "B L01";

    [Fact]
    public async Task Wall_facts_give_axis_ends_thickness_level_heights_and_joins()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            // A U of three walls: the middle one is joined at both ends, the two others at one end only.
            List<long> u = await CreateWallsAsync(client, typeId, levels[L00].Id, [[100, 100], [106, 100], [106, 104], [100, 104]]);
            cleanup.AddRange(u);
            JsonElement facts = (await ProbeAsync(dev, u)).GetProperty("facts");
            JsonElement walls = facts.GetProperty("touchedWalls");
            walls.GetArrayLength().Should().Be(3);

            (JsonElement first, bool firstA, bool firstB) = WallBetween(walls, 100, 100, 106, 100);
            (JsonElement middle, bool middleA, bool middleB) = WallBetween(walls, 106, 100, 106, 104);
            (JsonElement last, bool lastA, bool lastB) = WallBetween(walls, 106, 104, 100, 104);
            (firstA, firstB).Should().Be((false, true), "the first wall has a free start");
            (middleA, middleB).Should().Be((true, true), "the middle wall is joined at both ends");
            (lastA, lastB).Should().Be((true, false), "the last wall has a free end");

            double thickness = middle.GetProperty("thickness").GetDouble();
            thickness.Should().BeInRange(0.05, 1.0);
            foreach (JsonElement w in new[] { first, middle, last })
            {
                w.GetProperty("isStraight").GetBoolean().Should().BeTrue();
                w.GetProperty("typeId").GetInt64().Should().Be(typeId);
                w.GetProperty("levelId").GetInt64().Should().Be(levels[L00].Id);
                w.GetProperty("baseElevation").GetDouble().Should().BeApproximately(levels[L00].Elevation, 1e-6);
                w.GetProperty("topElevation").GetDouble().Should().BeApproximately(levels[L00].Elevation + 3.0, 1e-6);
                w.GetProperty("thickness").GetDouble().Should().BeApproximately(thickness, 1e-9);
            }

            // A wall that ends 2 cm short of the face of the last wall: free end, exact end point.
            double endY = 104 + (thickness / 2) + 0.02;
            List<long> shortWall = await CreateWallsAsync(client, typeId, levels[L00].Id, [[103, 108], [103, endY]]);
            cleanup.AddRange(shortWall);
            JsonElement shortFacts = (await ProbeAsync(dev, shortWall)).GetProperty("facts");
            (JsonElement s, bool sA, bool sB) = WallBetween(shortFacts.GetProperty("touchedWalls"), 103, 108, 103, endY);
            (sA, sB).Should().Be((false, false), "a wall 2 cm short of another is not joined");
            s.GetProperty("endY").GetDouble().Should().BeApproximately(endY, 1e-6);
            shortFacts.GetProperty("neighbourWalls").EnumerateArray().Select(n => n.GetProperty("id").GetInt64())
                .Should().Equal([last.GetProperty("id").GetInt64()], "only the last wall of the U is within 1 m of the short wall's box");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Walls_on_two_levels_have_base_and_top_on_one_scale()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            List<long> lower = await CreateWallsAsync(client, typeId, levels[L00].Id, [[110, 120], [116, 120]], height: 3.0);
            cleanup.AddRange(lower);
            List<long> upper = await CreateWallsAsync(client, typeId, levels[L01].Id, [[110, 120], [116, 120]], height: 2.5, baseOffset: 0.2);
            cleanup.AddRange(upper);

            JsonElement facts = (await ProbeAsync(dev, lower.Concat(upper))).GetProperty("facts");
            JsonElement low = facts.GetProperty("touchedWalls").EnumerateArray().Single(w => w.GetProperty("id").GetInt64() == lower[0]);
            JsonElement high = facts.GetProperty("touchedWalls").EnumerateArray().Single(w => w.GetProperty("id").GetInt64() == upper[0]);

            low.GetProperty("baseElevation").GetDouble().Should().BeApproximately(levels[L00].Elevation, 1e-6);
            low.GetProperty("topElevation").GetDouble().Should().BeApproximately(levels[L00].Elevation + 3.0, 1e-6);
            high.GetProperty("levelId").GetInt64().Should().Be(levels[L01].Id);
            high.GetProperty("baseElevation").GetDouble().Should().BeApproximately(levels[L01].Elevation + 0.2, 1e-6, "base = level elevation + base offset, in the project frame");
            high.GetProperty("topElevation").GetDouble().Should().BeApproximately(levels[L01].Elevation + 2.7, 1e-6);

            // Same plan position, different levels: the heights do not intersect, so the overlap rule cannot fire.
            Math.Min(low.GetProperty("topElevation").GetDouble(), high.GetProperty("topElevation").GetDouble())
                .Should().BeLessThan(Math.Max(low.GetProperty("baseElevation").GetDouble(), high.GetProperty("baseElevation").GetDouble()));
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_wall_at_an_arbitrary_angle_has_its_ends_in_the_project_frame()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            double angle = 37.3 * Math.PI / 180;
            double[] start = [120.0, 100.0];
            double[] end = [120.0 + (5 * Math.Cos(angle)), 100.0 + (5 * Math.Sin(angle))];
            List<long> wall = await CreateWallsAsync(client, typeId, levels[L00].Id, [start, end]);
            cleanup.AddRange(wall);

            JsonElement w = (await ProbeAsync(dev, wall)).GetProperty("facts").GetProperty("touchedWalls")[0];
            w.GetProperty("startX").GetDouble().Should().BeApproximately(start[0], 1e-6);
            w.GetProperty("startY").GetDouble().Should().BeApproximately(start[1], 1e-6);
            w.GetProperty("endX").GetDouble().Should().BeApproximately(end[0], 1e-6);
            w.GetProperty("endY").GetDouble().Should().BeApproximately(end[1], 1e-6);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Neighbours_are_the_untouched_walls_within_one_metre()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            List<long> near = await CreateWallsAsync(client, typeId, levels[L00].Id, [[140, 100.8], [146, 100.8]]);
            List<long> far = await CreateWallsAsync(client, typeId, levels[L00].Id, [[140, 106], [146, 106]]);
            List<long> touched = await CreateWallsAsync(client, typeId, levels[L00].Id, [[140, 100], [146, 100]]);
            cleanup.AddRange(near.Concat(far).Concat(touched));

            JsonElement facts = (await ProbeAsync(dev, touched)).GetProperty("facts");
            List<long> neighbours = facts.GetProperty("neighbourWalls").EnumerateArray().Select(n => n.GetProperty("id").GetInt64()).ToList();
            neighbours.Should().Contain(near, "a wall 0.8 m away is a neighbour");
            neighbours.Should().NotContain(far, "a wall 6 m away is not");
            neighbours.Should().NotContain(touched, "a touched wall is never a neighbour");

            JsonElement both = (await ProbeAsync(dev, touched.Concat(near))).GetProperty("facts");
            both.GetProperty("neighbourWalls").EnumerateArray().Select(n => n.GetProperty("id").GetInt64()).Should().NotContain(near.Concat(touched));
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Grid_facts_give_the_directions_of_straight_grids()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            string suffix = Guid.NewGuid().ToString("N")[..6];
            JsonElement g1 = await CallSuccessAsync(client, "create_grid", new Dictionary<string, object?>
            {
                ["name"] = "ProbeV" + suffix,
                ["start"] = new[] { 150.0, 90.0 },
                ["end"] = new[] { 150.0, 120.0 },
                ["idempotencyKey"] = NewKey("grid1"),
            });
            double a = 30 * Math.PI / 180;
            JsonElement g2 = await CallSuccessAsync(client, "create_grid", new Dictionary<string, object?>
            {
                ["name"] = "ProbeD" + suffix,
                ["start"] = new[] { 150.0, 90.0 },
                ["end"] = new[] { 150.0 + (20 * Math.Cos(a)), 90.0 + (20 * Math.Sin(a)) },
                ["idempotencyKey"] = NewKey("grid2"),
            });
            long vertical = Created(g1)[0];
            long diagonal = Created(g2)[0];
            cleanup.Add(vertical);
            cleanup.Add(diagonal);
            List<long> wall = await CreateWallsAsync(client, typeId, levels[L00].Id, [[152, 95], [157, 95]]);
            cleanup.AddRange(wall);

            JsonElement grids = (await ProbeAsync(dev, wall)).GetProperty("facts").GetProperty("grids");
            JsonElement v = grids.EnumerateArray().Single(g => g.GetProperty("id").GetInt64() == vertical);
            JsonElement d = grids.EnumerateArray().Single(g => g.GetProperty("id").GetInt64() == diagonal);
            Math.Abs(v.GetProperty("dirX").GetDouble()).Should().BeApproximately(0, 1e-9);
            Math.Abs(v.GetProperty("dirY").GetDouble()).Should().BeApproximately(1, 1e-9);
            Math.Abs(d.GetProperty("dirX").GetDouble()).Should().BeApproximately(Math.Cos(a), 1e-9);
            Math.Abs(d.GetProperty("dirY").GetDouble()).Should().BeApproximately(Math.Sin(a), 1e-9);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Room_facts_tell_enclosed_open_and_unplaced_rooms()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            List<long> walls = await CreateWallsAsync(client, typeId, levels[L00].Id, [[160, 100], [164, 100], [164, 103], [160, 103]], closed: true);
            cleanup.AddRange(walls);
            JsonElement roomWrite = await CallSuccessAsync(client, "create_room", new Dictionary<string, object?>
            {
                ["levelId"] = levels[L00].Id,
                ["point"] = new[] { 162.0, 101.5 },
                ["idempotencyKey"] = NewKey("room"),
            });
            JsonElement created = roomWrite.GetProperty("data").GetProperty("data").GetProperty("rooms")[0];
            long roomId = created.GetProperty("element").GetProperty("id").GetInt64();
            double toolArea = created.GetProperty("area").GetDouble();
            cleanup.Add(roomId);

            JsonElement enclosedProbe = await ProbeAsync(dev, [roomId]);
            Log("room probe: " + enclosedProbe.GetRawText());
            enclosedProbe.GetProperty("facts").GetProperty("samples").GetArrayLength().Should().Be(0, enclosedProbe.GetProperty("problems").GetRawText());
            JsonElement enclosed = enclosedProbe.GetProperty("facts").GetProperty("touchedRooms")[0];
            enclosed.GetProperty("isPlaced").GetBoolean().Should().BeTrue();
            enclosed.GetProperty("area").GetDouble().Should().BeApproximately(toolArea, 0.01, "the probe reads the area create_room reported");

            // Delete one wall: the room stays placed in an open bay, without area.
            _ = await CallSuccessAsync(client, "delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { walls[0] }, ["confirm"] = true, ["idempotencyKey"] = NewKey("open") });
            cleanup.Remove(walls[0]);
            JsonElement open = (await ProbeAsync(dev, [], [roomId])).GetProperty("facts").GetProperty("touchedRooms")[0];
            open.GetProperty("isPlaced").GetBoolean().Should().BeTrue();
            open.GetProperty("area").GetDouble().Should().Be(0);

            // No write tool makes a room without location: the hook does.
            long unplaced = (await DevAsync(dev, "{\"action\":\"unplacedRoom\"}")).GetProperty("id").GetInt64();
            cleanup.Add(unplaced);
            JsonElement notPlaced = (await ProbeAsync(dev, [unplaced])).GetProperty("facts").GetProperty("touchedRooms")[0];
            notPlaced.GetProperty("isPlaced").GetBoolean().Should().BeFalse();
            notPlaced.GetProperty("area").GetDouble().Should().Be(0);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_second_wall_at_the_same_place_is_a_duplicate_candidate_and_its_revit_warning_is_one_fact()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            List<long> first = await CreateWallsAsync(client, typeId, levels[L00].Id, [[180, 100], [185, 100]]);
            cleanup.AddRange(first);
            JsonElement second = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 180.0, 100.0 }, new[] { 185.0, 100.0 } },
                ["typeId"] = typeId,
                ["baseLevelId"] = levels[L00].Id,
                ["height"] = 3.0,
                ["idempotencyKey"] = NewKey("duplicate"),
            });
            List<long> duplicate = Created(second);
            cleanup.AddRange(duplicate);
            Log("response warnings: " + (second.TryGetProperty("warnings", out JsonElement rw) ? rw.GetRawText() : "none"));

            JsonElement facts = (await ProbeAsync(dev, duplicate, lastWriteFailures: true)).GetProperty("facts");
            Log("facts: " + facts.GetRawText());
            facts.GetProperty("duplicateGroups").EnumerateArray()
                .Select(g => g.EnumerateArray().Select(e => e.GetInt64()).OrderBy(i => i).ToArray())
                .Should().ContainEquivalentOf(new[] { first[0], duplicate[0] }.OrderBy(i => i).ToArray(), "RelationshipRules.FindDuplicateGroups groups the two walls");

            // Observation 3 (ADR 0031): the overlap warning the failure preprocessor dismissed is in the captured failures.
            JsonElement warnings = facts.GetProperty("warnings");
            warnings.GetArrayLength().Should().Be(1, "one captured failure, one fact");
            warnings[0].GetProperty("elementIds").EnumerateArray().Select(e => e.GetInt64()).Should().Contain(duplicate[0]).And.Contain(first[0]);
            warnings[0].GetProperty("textClass").GetString().Should().Be("FreeText");
            warnings[0].GetProperty("hasText").GetBoolean().Should().BeTrue();

            JsonElement lastWrite = await CallSuccessAsync(client, "qa_check", new Dictionary<string, object?> { ["check"] = "last_write" });
            Log("qa_check last_write: " + lastWrite.GetProperty("data").GetRawText());
            JsonElement docWarnings = await CallSuccessAsync(client, "qa_check", new Dictionary<string, object?> { ["check"] = "warnings" });
            bool inDocument = docWarnings.GetProperty("data").GetProperty("items").EnumerateArray()
                .Any(i => i.TryGetProperty("element", out JsonElement e) && e.ValueKind == JsonValueKind.Object
                    && (e.GetProperty("id").GetInt64() == duplicate[0] || e.GetProperty("id").GetInt64() == first[0]));
            Log("observation 3: dismissed warning also in Document.GetWarnings = " + inDocument.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Two_floors_sharing_an_edge_are_not_duplicates_through_their_sketch_lines()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Floors" });
        long typeId = types.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        var cleanup = new List<long>();
        try
        {
            // The edge x = 304 is in both sketches.
            List<long> first = await CreateFloorAsync(client, typeId, levels[L00].Id, [[300, 100], [304, 100], [304, 104], [300, 104]]);
            cleanup.AddRange(first);
            List<long> second = await CreateFloorAsync(client, typeId, levels[L00].Id, [[304, 100], [308, 100], [308, 104], [304, 104]]);
            cleanup.AddRange(second);

            JsonElement facts = (await ProbeAsync(dev, second)).GetProperty("facts");
            Log("facts: " + facts.GetRawText());
            facts.GetProperty("duplicateGroups").GetArrayLength().Should().Be(0, "sketch lines of two sketches are not compared");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Above_the_sample_size_the_first_elements_are_read_and_a_sample_fact_says_so()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            double[][] zigzag = [.. Enumerable.Range(0, 13).Select(i => new[] { 200.0 + (i * 2.0), 100.0 + ((i % 2) * 2.0) })];
            List<long> walls = await CreateWallsAsync(client, typeId, levels[L00].Id, zigzag);
            cleanup.AddRange(walls);
            walls.Should().HaveCount(12);

            JsonElement facts = (await ProbeAsync(dev, walls, sampleSize: 5)).GetProperty("facts");
            facts.GetProperty("examinedCount").GetInt32().Should().Be(5);
            facts.GetProperty("touchedWalls").EnumerateArray().Select(w => w.GetProperty("id").GetInt64()).Should().Equal(walls.OrderBy(i => i).Take(5));
            JsonElement sample = facts.GetProperty("samples").EnumerateArray().Single(s => s.GetProperty("reason").GetString() == "sampled");
            sample.GetProperty("examined").GetInt32().Should().Be(5);
            sample.GetProperty("total").GetInt32().Should().Be(12);
            facts.GetProperty("neighbourWalls").EnumerateArray().Select(n => n.GetProperty("id").GetInt64()).Should().NotIntersectWith(walls, "walls left out of the sample are still touched");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Observation_joins_and_room_area_inside_a_transaction_group_that_is_assimilated()
    {
        JsonElement result = await ObserveAsync("assimilate", 230);
        AssertCurrent(result, "inGroupAfterCommit");
        AssertCurrent(result, "afterAssimilate");
    }

    [Fact]
    public async Task Observation_joins_and_room_area_inside_a_transaction_group_that_is_rolled_back_like_a_dry_run()
    {
        JsonElement result = await ObserveAsync("rollBack", 250);
        AssertCurrent(result, "inGroupAfterCommit");
    }

    private static async Task<JsonElement> ObserveAsync(string finish, double x)
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await BuildingLevelsAsync(client);
        JsonElement result = await DevAsync(
            dev,
            "{\"action\":\"observeGroup\",\"finish\":\"" + finish + "\",\"levelId\":" + Invariant(levels[L00].Id) + ",\"x\":" + Invariant(x) + ",\"y\":100}");
        Log("observation (" + finish + "): " + result.GetRawText());
        return result;
    }

    private static void AssertCurrent(JsonElement result, string stage)
    {
        JsonElement reading = result.GetProperty("readings").EnumerateArray().Single(r => r.GetProperty("stage").GetString() == stage);
        reading.GetProperty("joinedEnds").GetInt32().Should().Be(8, stage + ": the 8 ends of a closed rectangle are joined");
        reading.GetProperty("roomPlaced").GetBoolean().Should().BeTrue();
        reading.GetProperty("roomAreaSquareMetres").GetDouble().Should().BeGreaterThan(0, stage + ": the room in the rectangle has its area");
        if (stage == "inGroupAfterCommit")
        {
            result.GetProperty("problems").GetArrayLength().Should().Be(0, result.GetProperty("problems").GetRawText());
            JsonElement facts = result.GetProperty("probeFactsInGroup");
            facts.GetProperty("samples").GetArrayLength().Should().Be(0, "nothing was skipped");
            facts.GetProperty("touchedWalls").EnumerateArray().Should().AllSatisfy(w =>
            {
                w.GetProperty("joinedAtStart").GetBoolean().Should().BeTrue();
                w.GetProperty("joinedAtEnd").GetBoolean().Should().BeTrue();
            });
            facts.GetProperty("touchedRooms")[0].GetProperty("area").GetDouble().Should().BeGreaterThan(0);
        }
    }

    private static async Task<Dictionary<string, (long Id, double Elevation)>> BuildingLevelsAsync(McpClient client)
    {
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey(L00) && levels.ContainsKey(L01), "Requires BIMproxy-Test-Building.rvt (levels B L00 and B L01).");
        return levels;
    }

    private static async Task<List<long>> CreateFloorAsync(McpClient client, long typeId, long levelId, double[][] outline) =>
        Created(await CallSuccessAsync(client, "create_floor", new Dictionary<string, object?>
        {
            ["levelId"] = levelId,
            ["typeId"] = typeId,
            ["outline"] = outline,
            ["idempotencyKey"] = NewKey("floor"),
        }));
}
