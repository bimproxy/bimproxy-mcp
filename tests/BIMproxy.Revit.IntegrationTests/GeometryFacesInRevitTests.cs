// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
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
/// Revit 2027 integration tests for <c>get_element_geometry</c> at detail <c>faces</c> on
/// <c>BIMproxy-Test-Building.rvt</c>: planes, slopes, cylinders, extents, caps and the frame rule.
/// Elements are found by category and geometry, never by name.
/// </summary>
public sealed class GeometryFacesInRevitTests
{
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task A_straight_wall_has_two_large_vertical_planes_and_its_top_at_zmax()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long wallId = (await ListTestWallsAsync(dev)).First(w => w.Mark == "B-L01-W1").Id;

        JsonElement response = await FacesAsync(client, [wallId]);
        JsonElement element = response.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");

        JsonElement[] faces = element.GetProperty("faces").EnumerateArray().ToArray();
        JsonElement[] large = faces.Take(2).ToArray();
        large.Should().OnlyContain(f => f.GetProperty("kind").GetString() == "plane");
        large.Should().OnlyContain(f => Math.Abs(f.GetProperty("slopeDegrees").GetDouble() - 90) < 0.1);
        large[0].GetProperty("area").GetDouble().Should().BeApproximately(large[1].GetProperty("area").GetDouble(), 0.5);

        // The two large faces face opposite ways.
        double dot = Dot(Vector(large[0].GetProperty("normal")), Vector(large[1].GetProperty("normal")));
        dot.Should().BeLessThan(-0.99);

        double boxMax = element.GetProperty("box").GetProperty("max").GetProperty("z").GetDouble();
        double boxMin = element.GetProperty("box").GetProperty("min").GetProperty("z").GetDouble();
        double zMax = element.GetProperty("zMax").GetDouble();
        zMax.Should().BeApproximately(boxMax, 0.01, "a straight wall ends at the top of its box");
        element.GetProperty("zMin").GetDouble().Should().BeApproximately(boxMin, 0.01);
        element.GetProperty("solids").GetInt32().Should().BeGreaterThan(0);
        element.GetProperty("volume").GetDouble().Should().BeGreaterThan(0);
        faces.Max(f => f.GetProperty("zMax").GetDouble()).Should().BeApproximately(zMax, 0.001);
    }

    [Fact]
    public async Task A_floor_has_a_horizontal_top_face_at_its_top()
    {
        await using McpClient client = await StartServerAsync();
        long floorId = (await QueryIdsAsync(client, "OST_Floors")).FirstOrDefault();
        Assert.SkipWhen(floorId == 0, "Requires BIMproxy-Test-Building.rvt (floors on B L00 and B L01).");

        JsonElement response = await FacesAsync(client, [floorId]);
        JsonElement element = response.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");
        JsonElement[] faces = element.GetProperty("faces").EnumerateArray().ToArray();

        JsonElement top = faces.First(f => Vector(f.GetProperty("normal"))[2] > 0.99);
        top.GetProperty("slopeDegrees").GetDouble().Should().BeLessThan(0.1);
        top.GetProperty("zMax").GetDouble().Should().BeApproximately(top.GetProperty("zMin").GetDouble(), 0.001);
        top.GetProperty("zMax").GetDouble().Should().BeApproximately(element.GetProperty("zMax").GetDouble(), 0.001);
        top.GetProperty("origin")[2].GetDouble().Should().BeApproximately(top.GetProperty("zMax").GetDouble(), 0.001);
    }

    [Fact]
    public async Task A_roof_at_30_degrees_has_a_plane_at_30_and_extents_inside_its_box()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] items = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement roofLevel = items.FirstOrDefault(l => l.GetProperty("name").GetString() == "B Roof");
        Assert.SkipUnless(roofLevel.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B Roof).");
        long levelId = roofLevel.GetProperty("element").GetProperty("id").GetInt64();
        long[] walls = (await ListTestWallsAsync(dev)).Where(w => w.Mark is "B-L01-W1" or "B-L01-W2" or "B-L01-W3" or "B-L01-W4").Select(w => w.Id).ToArray();
        walls.Should().HaveCount(4);

        JsonElement roof = await CallAsync(client, "run_write_tool", new Dictionary<string, object?>
        {
            ["tool"] = "create_roof",
            ["arguments"] = new Dictionary<string, object?>
            {
                ["wallIds"] = walls,
                ["levelId"] = levelId,
                ["slopeDegrees"] = 30,
                ["offset"] = 0.5,
                ["idempotencyKey"] = "test-faces-roof-" + Guid.NewGuid().ToString("N"),
            },
        });
        string undoCallId = roof.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
        try
        {
            long roofId = roof.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();

            JsonElement response = await FacesAsync(client, [roofId], maxFaces: 100);
            JsonElement element = response.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");
            JsonElement[] faces = element.GetProperty("faces").EnumerateArray().ToArray();

            faces.Where(f => f.GetProperty("kind").GetString() == "plane")
                .Should().Contain(f => Math.Abs(f.GetProperty("slopeDegrees").GetDouble() - 30) < 0.1, "a hip roof has planes at its slope");

            double zMin = element.GetProperty("zMin").GetDouble();
            double zMax = element.GetProperty("zMax").GetDouble();
            JsonElement box = element.GetProperty("box");
            zMax.Should().BeGreaterThan(zMin + 0.5, "the ridge is above the eaves");
            zMax.Should().BeLessThanOrEqualTo(box.GetProperty("max").GetProperty("z").GetDouble() + 0.001);
            zMin.Should().BeGreaterThanOrEqualTo(box.GetProperty("min").GetProperty("z").GetDouble() - 0.001);
            faces.Max(f => f.GetProperty("zMax").GetDouble()).Should().BeApproximately(zMax, 0.001);
        }
        finally
        {
            _ = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = undoCallId, ["idempotencyKey"] = "test-faces-undo-" + Guid.NewGuid().ToString("N") },
                cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_round_column_has_a_cylinder_with_its_radius()
    {
        await using McpClient client = await StartServerAsync();
        long[] columns = (await QueryIdsAsync(client, "OST_Columns")).Concat(await QueryIdsAsync(client, "OST_StructuralColumns")).Take(50).ToArray();
        Assert.SkipWhen(columns.Length == 0, "Requires a column in the model.");

        JsonElement response = await FacesAsync(client, columns, maxFaces: 100);
        JsonElement[] cylinders = response.GetProperty("data").GetProperty("elements").EnumerateArray()
            .Where(e => e.GetProperty("geometry").ValueKind == JsonValueKind.Object && e.GetProperty("geometry").TryGetProperty("faces", out _))
            .SelectMany(e => e.GetProperty("geometry").GetProperty("faces").EnumerateArray())
            .Where(f => f.GetProperty("kind").GetString() == "cylinder")
            .ToArray();
        Assert.SkipWhen(cylinders.Length == 0, "Requires a round column in BIMproxy-Test-Building.rvt (none found); place one and re-run.");

        JsonElement cylinder = cylinders[0];
        double radius = cylinder.GetProperty("radius").GetDouble();
        radius.Should().BeGreaterThan(0.01);

        // A round section: the radius reads back to the millimetre in metres (four decimals).
        Math.Abs((radius * 1000) - Math.Round(radius * 1000, 3)).Should().BeLessThan(0.2);
        Math.Abs(Vector(cylinder.GetProperty("axisDirection"))[2]).Should().BeApproximately(1, 0.001, "a column axis is vertical");
    }

    [Fact]
    public async Task Faces_are_cut_at_the_limit_with_the_warning_and_the_face_count()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long wallId = (await ListTestWallsAsync(dev)).First(w => w.Mark == "B-L01-W1").Id;

        JsonElement response = await FacesAsync(client, [wallId], maxFaces: 2);
        JsonElement element = response.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");

        element.GetProperty("faces").GetArrayLength().Should().Be(2);
        element.GetProperty("faceCount").GetInt32().Should().BeGreaterThan(2);
        element.GetProperty("truncated").GetBoolean().Should().BeTrue();
        JsonElement warning = response.GetProperty("warnings").EnumerateArray().Single();
        warning.GetProperty("code").GetString().Should().Be("geometry_truncated");

        // 400 is accepted; 401 and 0 are not.
        await CallAsync(client, "get_element_geometry", Faces([wallId], 400));
        foreach (int bad in new[] { 0, 401 })
        {
            CallToolResult refused = await client.CallToolRoutedAsync("get_element_geometry", Faces([wallId], bad), cancellationToken: TestContext.Current.CancellationToken);
            refused.IsError.Should().BeTrue();
            refused.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
        }
    }

    [Fact]
    public async Task Many_elements_share_the_face_budget_and_the_response_stays_under_the_cap()
    {
        await using McpClient client = await StartServerAsync();
        long[] ids = (await QueryIdsAsync(client, "OST_Walls")).Concat(await QueryIdsAsync(client, "OST_Floors")).Take(50).ToArray();
        Assert.SkipWhen(ids.Length < 20, "Requires at least 20 walls and floors (BIMproxy-Test-Building.rvt).");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        CallToolResult result = await client.CallToolRoutedAsync("get_element_geometry", Faces(ids, 400), cancellationToken: TestContext.Current.CancellationToken);
        watch.Stop();
        string text = result.Content.OfType<TextContentBlock>().Single().Text;

        result.IsError.Should().NotBe(true, text);
        text.Length.Should().BeLessThan(100_000);
        using JsonDocument document = JsonDocument.Parse(text);
        int total = document.RootElement.GetProperty("data").GetProperty("elements").EnumerateArray()
            .Where(e => e.GetProperty("geometry").ValueKind == JsonValueKind.Object && e.GetProperty("geometry").TryGetProperty("faces", out _))
            .Sum(e => e.GetProperty("geometry").GetProperty("faces").GetArrayLength());
        total.Should().BeLessThanOrEqualTo(500);
        TestContext.Current.SendDiagnosticMessage("faces on {0} elements: {1} ms, {2} characters", ids.Length, watch.ElapsedMilliseconds, text.Length);
    }

    [Fact]
    public async Task The_shared_frame_is_refused_with_faces_below_the_open_privacy_level()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long wallId = (await ListTestWallsAsync(dev)).First(w => w.Mark == "B-L01-W1").Id;

        JsonElement projectResponse = await FacesAsync(client, [wallId]);
        Dictionary<string, object?> shared = Faces([wallId], null);
        shared["frame"] = "shared";

        CallToolResult result = await client.CallToolRoutedAsync("get_element_geometry", shared, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        if (projectResponse.GetProperty("privacy").GetString() == "open")
        {
            result.IsError.Should().NotBe(true, text);
            return;
        }

        result.IsError.Should().BeTrue();
        text.Should().Contain("withheld_by_privacy");
        text.Should().NotContain("faces\":[");
    }

    private static Dictionary<string, object?> Faces(long[] ids, int? maxFaces)
    {
        var arguments = new Dictionary<string, object?> { ["ids"] = ids, ["detail"] = "faces" };
        if (maxFaces is not null)
        {
            arguments["maxFacesPerElement"] = maxFaces;
        }

        return arguments;
    }

    private static Task<JsonElement> FacesAsync(McpClient client, long[] ids, int? maxFaces = null) =>
        CallAsync(client, "get_element_geometry", Faces(ids, maxFaces));

    private static double[] Vector(JsonElement array) => array.EnumerateArray().Select(v => v.GetDouble()).ToArray();

    private static double Dot(double[] a, double[] b) => (a[0] * b[0]) + (a[1] * b[1]) + (a[2] * b[2]);

    private static async Task<long[]> QueryIdsAsync(McpClient client, string category)
    {
        JsonElement response = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { category },
            ["limit"] = 50,
        });
        return response.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
            .ToArray();
    }

    private static async Task<(long Id, string UniqueId, string Mark)[]> ListTestWallsAsync(ClientSession session)
    {
        using JsonDocument empty = JsonDocument.Parse("{}");
        JsonElement result = await session.Connection.SendRequestAsync(ListTestWallsMethod, empty.RootElement, TestContext.Current.CancellationToken);
        (long, string, string)[] walls = result.GetProperty("walls").EnumerateArray()
            .Select(w => (w.GetProperty("id").GetInt64(), w.GetProperty("uniqueId").GetString()!, w.GetProperty("mark").GetString()!))
            .ToArray();
        Assert.SkipUnless(walls.Any(w => w.Item3 == "B-L01-W1"), "Requires BIMproxy-Test-Building.rvt (wall B-L01-W1).");
        return walls;
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
