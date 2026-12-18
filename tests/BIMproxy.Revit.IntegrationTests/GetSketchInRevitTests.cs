// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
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
/// Revit 2027 integration tests of <c>get_sketch</c> on <c>BIMproxy-Test-Building.rvt</c>. The floor, ceiling and hip roof are
/// drawn by the creation tools; the curved outline, the hole, the extruded roof and the filled region by the Debug-only hook
/// <c>bimproxy/dev/sketch</c>. Everything created is deleted at the end.
/// </summary>
public sealed class GetSketchInRevitTests
{
    private const string SketchMethod = IpcProtocol.DevMethodPrefix + "sketch";
    private const double Tolerance = 0.002;

    [Fact]
    public async Task A_floor_made_of_five_points_returns_the_same_five_points_with_its_level_and_plane()
    {
        await using McpClient client = await StartServerAsync();
        Level roof = await RoofLevelAsync(client);
        double[][] outline = [[30, 0], [36, 0], [38, 3], [36, 6], [30, 6]];
        var created = new List<long>();
        try
        {
            JsonElement floor = await WriteJsonAsync(client, "create_floor", new() { ["levelId"] = roof.Id, ["outline"] = outline });
            created.AddRange(VerificationSupport.Created(floor));

            JsonElement item = SketchItemOf(await SketchAsync(client, created));

            (item.TryGetProperty("kind", out JsonElement kindValue) ? kindValue.GetString() : null).Should().Be("floor", item.GetRawText());
            item.GetProperty("levelId").GetInt64().Should().Be(roof.Id);
            item.GetProperty("plane").GetProperty("normal")[2].GetDouble().Should().BeApproximately(1, 1e-6);
            item.GetProperty("plane").GetProperty("origin")[2].GetDouble().Should().BeApproximately(roof.Elevation, Tolerance);
            JsonElement[] loops = item.GetProperty("loops").EnumerateArray().ToArray();
            loops.Should().HaveCount(1);
            JsonElement[] curves = loops[0].EnumerateArray().ToArray();
            curves.Should().HaveCount(5);
            AssertChained(curves);
            curves.Select(c => c.GetProperty("kind").GetString()).Should().OnlyContain(k => k == "line");
            foreach (double[] vertex in outline)
            {
                curves.Should().Contain(
                    c => Math.Abs(Xy(c.GetProperty("start")).X - vertex[0]) < Tolerance && Math.Abs(Xy(c.GetProperty("start")).Y - vertex[1]) < Tolerance,
                    "the outline point (" + vertex[0] + ", " + vertex[1] + ") is a vertex of the sketch");
            }
        }
        finally
        {
            await VerificationSupport.DeleteAsync(client, created);
        }
    }

    [Fact]
    public async Task A_hip_roof_returns_definesSlope_and_the_angle_on_every_edge()
    {
        await using McpClient client = await StartServerAsync();
        Level roof = await RoofLevelAsync(client);
        var created = new List<long>();
        try
        {
            JsonElement response = await WriteJsonAsync(client, "create_roof", new()
            {
                ["levelId"] = roof.Id,
                ["outline"] = new[] { new[] { 30.0, 10.0 }, new[] { 36.0, 10.0 }, new[] { 36.0, 16.0 }, new[] { 30.0, 16.0 } },
                ["slopeDegrees"] = 30,
            });
            created.AddRange(VerificationSupport.Created(response));

            JsonElement item = SketchItemOf(await SketchAsync(client, created));

            (item.TryGetProperty("kind", out JsonElement kindValue) ? kindValue.GetString() : null).Should().Be("roof_footprint", item.GetRawText());
            JsonElement[] curves = item.GetProperty("loops")[0].EnumerateArray().ToArray();
            curves.Should().HaveCount(4);
            AssertChained(curves);
            foreach (JsonElement curve in curves)
            {
                curve.GetProperty("definesSlope").GetBoolean().Should().BeTrue();
                curve.GetProperty("slopeDegrees").GetDouble().Should().BeApproximately(30, 0.01);
            }
        }
        finally
        {
            await VerificationSupport.DeleteAsync(client, created);
        }
    }

    [Fact]
    public async Task A_ceiling_is_read_with_its_level()
    {
        await using McpClient client = await StartServerAsync();
        Level ground = await GroundLevelAsync(client);
        var created = new List<long>();
        try
        {
            JsonElement response = await WriteJsonAsync(client, "create_ceiling", new()
            {
                ["levelId"] = ground.Id,
                ["offset"] = 2.6,
                ["outline"] = new[] { new[] { 30.0, 20.0 }, new[] { 34.0, 20.0 }, new[] { 34.0, 24.0 }, new[] { 30.0, 24.0 } },
            });
            created.AddRange(VerificationSupport.Created(response));

            JsonElement item = SketchItemOf(await SketchAsync(client, created));

            (item.TryGetProperty("kind", out JsonElement kindValue) ? kindValue.GetString() : null).Should().Be("ceiling", item.GetRawText());
            item.GetProperty("levelId").GetInt64().Should().Be(ground.Id);
            item.GetProperty("loops")[0].GetArrayLength().Should().Be(4);
        }
        finally
        {
            await VerificationSupport.DeleteAsync(client, created);
        }
    }

    [Fact]
    public async Task A_floor_with_a_hole_returns_two_loops_outer_first_and_an_arc_with_its_centre_and_radius()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Level ground = await GroundLevelAsync(client);
        var created = new List<long>();
        try
        {
            // Outer loop: a rectangle closed by a half circle (centre 40, 3; radius 3). Hole: a 2 m square.
            string request =
                "{\"action\":\"floor\",\"levelId\":" + ground.Id.ToString(CultureInfo.InvariantCulture) + ",\"loops\":[" +
                "[{\"start\":[40,0],\"end\":[46,0]},{\"start\":[46,0],\"end\":[46,6]},{\"start\":[46,6],\"end\":[40,6]},{\"start\":[40,6],\"end\":[40,0],\"through\":[37,3]}]," +
                "[{\"start\":[42,2],\"end\":[44,2]},{\"start\":[44,2],\"end\":[44,4]},{\"start\":[44,4],\"end\":[42,4]},{\"start\":[42,4],\"end\":[42,2]}]]}";
            JsonElement floor = await dev.Connection.SendRequestAsync(SketchMethod, Json(request), Ct);
            created.Add(floor.GetProperty("id").GetInt64());

            JsonElement item = (await SketchAsync(client, created, frame: "internal")).GetProperty("elements")[0];

            JsonElement[][] loops = item.GetProperty("loops").EnumerateArray().Select(l => l.EnumerateArray().ToArray()).ToArray();
            loops.Should().HaveCount(2);
            loops[0].Should().HaveCount(4, "the outer loop comes first");
            loops[1].Should().HaveCount(4);
            AssertChained(loops[0]);
            AssertChained(loops[1]);
            JsonElement arc = loops[0].Single(c => c.GetProperty("kind").GetString() == "arc");
            arc.GetProperty("radius").GetDouble().Should().BeApproximately(3, Tolerance);
            Xy(arc.GetProperty("center")).X.Should().BeApproximately(40, Tolerance);
            Xy(arc.GetProperty("center")).Y.Should().BeApproximately(3, Tolerance);
            Xy(arc.GetProperty("through")).X.Should().BeApproximately(37, Tolerance);
            Xy(arc.GetProperty("through")).Y.Should().BeApproximately(3, Tolerance);
        }
        finally
        {
            await VerificationSupport.DeleteAsync(client, created);
        }
    }

    [Fact]
    public async Task An_extruded_roof_returns_one_open_profile_and_a_filled_region_its_boundary_in_the_view_plane()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Level ground = await GroundLevelAsync(client);
        var created = new List<long>();
        try
        {
            JsonElement roof = await dev.Connection.SendRequestAsync(SketchMethod, Json("{\"action\":\"extrusionRoof\",\"levelId\":" + ground.Id + "}"), Ct);
            created.Add(roof.GetProperty("id").GetInt64());
            created.Add(roof.GetProperty("referencePlaneId").GetInt64());
            JsonElement region = await dev.Connection.SendRequestAsync(SketchMethod, Json("{\"action\":\"filledRegion\"}"), Ct);
            created.Add(region.GetProperty("id").GetInt64());

            JsonElement elements = (await SketchAsync(client, [roof.GetProperty("id").GetInt64(), region.GetProperty("id").GetInt64()], frame: "internal")).GetProperty("elements");

            JsonElement extrusion = elements[0];
            extrusion.GetProperty("kind").GetString().Should().Be("roof_extrusion");
            extrusion.GetProperty("loops").GetArrayLength().Should().Be(1);
            extrusion.GetProperty("loops")[0].GetArrayLength().Should().Be(2);
            extrusion.GetProperty("loops")[0][0].TryGetProperty("definesSlope", out _).Should().BeFalse("only a footprint roof carries slope data");

            JsonElement filled = elements[1];
            filled.GetProperty("kind").GetString().Should().Be("filled_region");
            filled.GetProperty("loops")[0].GetArrayLength().Should().Be(4);
            Math.Abs(filled.GetProperty("plane").GetProperty("normal")[2].GetDouble()).Should().BeApproximately(1, 1e-6);
        }
        finally
        {
            await VerificationSupport.DeleteAsync(client, created);
        }
    }

    [Fact]
    public async Task Elements_without_a_sketch_answer_with_a_reason_and_unknown_ids_go_to_notFound()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Level ground = await GroundLevelAsync(client);
        long[] walls = await VerificationSupport.WallIdsAsync(dev);
        long wallType = await VerificationSupport.WallTypeIdAsync(client, dev);
        List<long> doors = await IdsAsync(client, "OST_Doors");
        const long missing = 999_999_999;

        JsonElement data = await SketchAsync(client, [walls[0], doors[0], ground.Id, wallType, missing]);

        JsonElement[] elements = data.GetProperty("elements").EnumerateArray().ToArray();
        elements.Should().HaveCount(4);
        JsonElement wall = elements[0];
        wall.GetProperty("loops").ValueKind.Should().Be(JsonValueKind.Null);
        wall.GetProperty("reason").GetString().Should().Be("no_sketch");
        wall.GetProperty("kind").GetString().Should().Be("wall_profile");
        elements[1].GetProperty("loops").ValueKind.Should().Be(JsonValueKind.Null);
        elements[1].GetProperty("reason").GetString().Should().Be("not_sketch_based");
        elements[2].GetProperty("reason").GetString().Should().Be("not_sketch_based");
        elements[3].GetProperty("reason").GetString().Should().Be("element_type");
        data.GetProperty("notFound").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(missing);
    }

    [Fact]
    public async Task The_response_is_numbers_and_ids_only_and_the_shared_frame_follows_the_privacy_level()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long[] walls = await VerificationSupport.WallIdsAsync(dev);

        CallToolResult result = await client.CallToolRoutedAsync("get_sketch", new Dictionary<string, object?> { ["ids"] = new[] { walls[0] } }, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        AssertNoCanary(text, "get_sketch");
        text.Should().NotContain("BIMproxy-Test-");
        using (JsonDocument document = JsonDocument.Parse(text))
        {
            document.RootElement.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
            document.RootElement.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Equal("document.title");
        }

        CallToolResult shared = await client.CallToolRoutedAsync("get_sketch", new Dictionary<string, object?> { ["ids"] = new[] { walls[0] }, ["frame"] = "shared" }, cancellationToken: Ct);
        using JsonDocument sharedDocument = JsonDocument.Parse(Text(shared));
        if (sharedDocument.RootElement.TryGetProperty("privacy", out JsonElement privacy) && privacy.GetString() != "open")
        {
            shared.IsError.Should().BeTrue();
            Text(shared).Should().Contain("withheld_by_privacy");
        }
    }

    // A creation lists every element Revit added (the sketch too): the item to check is the one that has a sketch.
    private static JsonElement SketchItemOf(JsonElement data) =>
        data.GetProperty("elements").EnumerateArray().First(e => e.TryGetProperty("kind", out _));

    private static async Task<JsonElement> SketchAsync(McpClient client, IEnumerable<long> ids, string? frame = null)
    {
        var arguments = new Dictionary<string, object?> { ["ids"] = ids.ToArray() };
        if (frame is not null)
        {
            arguments["frame"] = frame;
        }

        return (await ReadJsonAsync(client, "get_sketch", arguments)).GetProperty("data");
    }

    // Each curve starts where the previous one ends, and the loop closes.
    private static void AssertChained(JsonElement[] curves)
    {
        for (int i = 0; i < curves.Length; i++)
        {
            (double x, double y) end = Xy(curves[i].GetProperty("end"));
            (double x, double y) next = Xy(curves[(i + 1) % curves.Length].GetProperty("start"));
            next.x.Should().BeApproximately(end.x, Tolerance);
            next.y.Should().BeApproximately(end.y, Tolerance);
        }
    }

    private static (double X, double Y) Xy(JsonElement point) => (point[0].GetDouble(), point[1].GetDouble());

    private static async Task<Level> GroundLevelAsync(McpClient client) => (await LevelsAsync(client))[0];

    private static async Task<Level> RoofLevelAsync(McpClient client) => (await LevelsAsync(client))[2];

    // The levels by elevation (lowest first); skips unless the active model is the Building test model.
    private static async Task<List<Level>> LevelsAsync(McpClient client)
    {
        JsonElement response = await CallJsonAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] items = response.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            items.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");
        return items.Select(l => new Level(l.GetProperty("element").GetProperty("id").GetInt64(), l.GetProperty("elevation").GetDouble())).ToList();
    }

    private sealed record Level(long Id, double Elevation);
}
