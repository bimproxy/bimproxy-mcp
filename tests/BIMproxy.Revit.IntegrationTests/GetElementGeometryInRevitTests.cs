// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end integration tests for <c>get_element_geometry</c> against Revit 2027
/// on both <c>BIMproxy-Test-Levels.rvt</c> and <c>BIMproxy-Test-Offset.rvt</c>.
/// </summary>
public sealed class GetElementGeometryInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Reads_wall_box_location_curves_grid_line_level_type_and_not_found()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (wall W-01 and Grid A).");
        (long wallId, _, _) = walls.Single(w => w.Mark == "W-01");

        JsonElement levelsResponse = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        long levelId = levelsResponse.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

        JsonElement gridsResponse = await CallAsync(client, "list_grids", new Dictionary<string, object?>());
        JsonElement gridA = gridsResponse.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(g => g.GetProperty("name").GetString() == "A");
        long gridAId = gridA.GetProperty("element").GetProperty("id").GetInt64();

        JsonElement wallMeta = await CallAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { wallId } });
        long wallTypeId = wallMeta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();

        const long missingId = 999_999_999;

        // Default detail='box', frame='project'.
        JsonElement boxResponse = await CallAsync(client, "get_element_geometry", new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallId, levelId, wallTypeId, missingId },
        });

        boxResponse.GetProperty("privacy").GetString().Should().Be("protected");
        boxResponse.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
        boxResponse.GetRawText().Should().NotContain("BIMproxy-Test-");
        boxResponse.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        boxResponse.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");
        boxResponse.GetProperty("warnings").GetArrayLength().Should().Be(0);

        JsonElement boxData = boxResponse.GetProperty("data");
        boxData.GetProperty("frame").GetString().Should().Be("project");
        boxData.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        boxData.GetProperty("units").GetProperty("angle").GetString().Should().Be("deg");
        boxData.GetProperty("units").GetProperty("angleReference").GetString().Should().Be("project_north");
        boxData.GetProperty("notFound").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(missingId);

        JsonElement[] boxElements = boxData.GetProperty("elements").EnumerateArray().ToArray();
        boxElements.Should().HaveCount(3);

        // Wall has a valid 6 m x thickness x 3 m bounding box, and no location/curves at detail='box'.
        JsonElement wallGeom = boxElements[0].GetProperty("geometry");
        wallGeom.ValueKind.Should().Be(JsonValueKind.Object);
        wallGeom.TryGetProperty("location", out _).Should().BeFalse();
        wallGeom.TryGetProperty("curves", out _).Should().BeFalse();
        JsonElement wallBox = wallGeom.GetProperty("box");
        double dx = wallBox.GetProperty("max").GetProperty("x").GetDouble() - wallBox.GetProperty("min").GetProperty("x").GetDouble();
        double dz = wallBox.GetProperty("max").GetProperty("z").GetDouble() - wallBox.GetProperty("min").GetProperty("z").GetDouble();
        dx.Should().BeApproximately(6.0, 0.5);
        dz.Should().BeApproximately(3.0, 0.01);

        // Level returns explicit geometry: null with reason 'no_geometry', or a valid box if Revit supplies one.
        JsonElement levelItem = boxElements[1];
        levelItem.TryGetProperty("geometry", out JsonElement levelGeom).Should().BeTrue("geometry property must be serialized even when null");
        if (levelGeom.ValueKind == JsonValueKind.Null)
        {
            levelItem.GetProperty("reason").GetString().Should().Be("no_geometry");
        }
        else
        {
            levelGeom.GetProperty("box").ValueKind.Should().Be(JsonValueKind.Object);
        }

        // ElementType returns explicit geometry: null with reason 'element_type'.
        JsonElement typeItem = boxElements[2];
        typeItem.GetProperty("geometry").ValueKind.Should().Be(JsonValueKind.Null);
        typeItem.GetProperty("reason").GetString().Should().Be("element_type");

        // detail='location' on wall W-01 returns its 6 m LocationCurve line.
        JsonElement locResponse = await CallAsync(client, "get_element_geometry", new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallId },
            ["detail"] = "location",
        });
        JsonElement wallLoc = locResponse.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("location");
        wallLoc.GetProperty("kind").GetString().Should().Be("curve");
        JsonElement wallCurve = wallLoc.GetProperty("curve");
        wallCurve.GetProperty("kind").GetString().Should().Be("line");
        JsonElement[] wallLocPts = wallCurve.GetProperty("points").EnumerateArray().ToArray();
        wallLocPts.Should().HaveCount(2);
        Distance(wallLocPts[0], wallLocPts[1]).Should().BeApproximately(6.0, 0.01);

        // detail='curves' on Grid A returns a straight line with 2 points of length 20 m.
        JsonElement gridResponse = await CallAsync(client, "get_element_geometry", new Dictionary<string, object?>
        {
            ["ids"] = new[] { gridAId },
            ["detail"] = "curves",
        });
        JsonElement gridGeom = gridResponse.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");
        JsonElement[] gridCurves = gridGeom.GetProperty("curves").EnumerateArray().ToArray();
        gridCurves.Should().ContainSingle();
        gridCurves[0].GetProperty("kind").GetString().Should().Be("line");
        JsonElement[] gridPts = gridCurves[0].GetProperty("points").EnumerateArray().ToArray();
        gridPts.Should().HaveCount(2);
        Distance(gridPts[0], gridPts[1]).Should().BeApproximately(20.0, 0.01);
    }

    [Fact]
    public async Task Truncates_curves_past_max_curves_per_element_with_warning()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (wall W-01 and Grid A).");
        (long wallId, _, _) = walls.Single(w => w.Mark == "W-01");

        JsonElement response = await CallAsync(client, "get_element_geometry", new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallId },
            ["detail"] = "curves",
            ["maxCurvesPerElement"] = 3,
        });

        JsonElement geom = response.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");
        geom.GetProperty("curves").GetArrayLength().Should().Be(3);
        geom.GetProperty("truncated").GetBoolean().Should().BeTrue();

        JsonElement[] warnings = response.GetProperty("warnings").EnumerateArray().ToArray();
        warnings.Should().ContainSingle();
        warnings[0].GetProperty("code").GetString().Should().Be("geometry_truncated");
    }

    [Fact]
    public async Task Rejects_invalid_arguments_cleanly()
    {
        await using McpClient client = await StartServerAsync();

        foreach (Dictionary<string, object?> badArgs in new[]
        {
            new Dictionary<string, object?> { ["ids"] = Array.Empty<long>() },
            new Dictionary<string, object?> { ["ids"] = new[] { 1L }, ["frame"] = "wgs84" },
            new Dictionary<string, object?> { ["ids"] = new[] { 1L }, ["detail"] = "mesh" },
            new Dictionary<string, object?> { ["ids"] = new[] { 1L }, ["maxCurvesPerElement"] = 0 },
            new Dictionary<string, object?> { ["ids"] = new[] { 1L }, ["maxCurvesPerElement"] = 2001 },
        })
        {
            CallToolResult result = await client.CallToolRoutedAsync(
                "get_element_geometry",
                badArgs,
                cancellationToken: TestContext.Current.CancellationToken);
            result.IsError.Should().BeTrue();
            result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
        }
    }

    [Fact]
    public async Task Offset_model_separates_project_internal_and_shared_frames()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement levelsResponse = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        double l00Elevation = levelsResponse.GetProperty("data").GetProperty("items")[0].GetProperty("elevation").GetDouble();
        Assert.SkipUnless(Math.Abs(l00Elevation - (-10.0)) < 0.01, "Offset coordinate test requires BIMproxy-Test-Offset.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Offset.rvt).");

        (long wallId, _, _) = (await ListTestWallsAsync()).Single(w => w.Mark == "W-01");
        JsonElement gridsResponse = await CallAsync(client, "list_grids", new Dictionary<string, object?>());
        long gridAId = gridsResponse.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(g => g.GetProperty("name").GetString() == "A")
            .GetProperty("element").GetProperty("id").GetInt64();

        JsonElement projResp = await CallAsync(client, "get_element_geometry", new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallId },
            ["frame"] = "project",
            ["detail"] = "location",
        });
        JsonElement intResp = await CallAsync(client, "get_element_geometry", new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallId },
            ["frame"] = "internal",
            ["detail"] = "location",
        });

        // The shared frame carries the real-world position of the building: it is refused below the Open privacy level.
        var sharedArguments = new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallId, gridAId },
            ["frame"] = "shared",
            ["detail"] = "curves",
        };
        if (projResp.GetProperty("privacy").GetString() != "open")
        {
            CallToolResult refused = await client.CallToolRoutedAsync("get_element_geometry", sharedArguments, cancellationToken: TestContext.Current.CancellationToken);
            refused.IsError.Should().BeTrue();
            refused.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("withheld_by_privacy");
            return;
        }

        JsonElement sharedResp = await CallAsync(client, "get_element_geometry", sharedArguments);

        // Envelope and data frame/unit declarations.
        projResp.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");
        projResp.GetProperty("data").GetProperty("frame").GetString().Should().Be("project");
        projResp.GetProperty("data").GetProperty("units").GetProperty("angleReference").GetString().Should().Be("project_north");

        intResp.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("internal");
        intResp.GetProperty("data").GetProperty("frame").GetString().Should().Be("internal");
        intResp.GetProperty("data").GetProperty("units").GetProperty("angleReference").GetString().Should().Be("project_north");

        sharedResp.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("shared");
        sharedResp.GetProperty("data").GetProperty("frame").GetString().Should().Be("shared");
        sharedResp.GetProperty("data").GetProperty("units").GetProperty("angleReference").GetString().Should().Be("true_north");

        // Wall W-01 differs by exactly 10.0 m along Z between internal and project frames.
        JsonElement projGeom = projResp.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");
        JsonElement intGeom = intResp.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");

        double projMinZ = projGeom.GetProperty("box").GetProperty("min").GetProperty("z").GetDouble();
        double intMinZ = intGeom.GetProperty("box").GetProperty("min").GetProperty("z").GetDouble();
        double projMaxZ = projGeom.GetProperty("box").GetProperty("max").GetProperty("z").GetDouble();
        double intMaxZ = intGeom.GetProperty("box").GetProperty("max").GetProperty("z").GetDouble();

        (intMinZ - projMinZ).Should().BeApproximately(10.0, 0.001);
        (intMaxZ - projMaxZ).Should().BeApproximately(10.0, 0.001);
        projGeom.GetProperty("box").GetProperty("min").GetProperty("x").GetDouble()
            .Should().BeApproximately(intGeom.GetProperty("box").GetProperty("min").GetProperty("x").GetDouble(), 0.001);
        projGeom.GetProperty("box").GetProperty("min").GetProperty("y").GetDouble()
            .Should().BeApproximately(intGeom.GetProperty("box").GetProperty("min").GetProperty("y").GetDouble(), 0.001);

        // Shared coordinates on BIMproxy-Test-Offset.rvt: internal origin -> (100, 200, 5) m, rotated 30 deg from True North.
        JsonElement sharedWall = sharedResp.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry");
        double sharedMinZ = sharedWall.GetProperty("box").GetProperty("min").GetProperty("z").GetDouble();
        double sharedMaxZ = sharedWall.GetProperty("box").GetProperty("max").GetProperty("z").GetDouble();
        (sharedMinZ - intMinZ).Should().BeApproximately(5.0, 0.001);
        (sharedMaxZ - intMaxZ).Should().BeApproximately(5.0, 0.001);

        JsonElement sharedGrid = sharedResp.GetProperty("data").GetProperty("elements")[1].GetProperty("geometry");
        JsonElement[] sharedGridPts = sharedGrid.GetProperty("curves")[0].GetProperty("points").EnumerateArray().ToArray();
        sharedGridPts.Should().HaveCount(2);

        // Grid A starts at internal (0, 0, 0) -> shared (100, 200, 5), and has length 20 m rotated 30 deg.
        sharedGridPts[0].GetProperty("x").GetDouble().Should().BeApproximately(100.0, 0.001);
        sharedGridPts[0].GetProperty("y").GetDouble().Should().BeApproximately(200.0, 0.001);
        sharedGridPts[0].GetProperty("z").GetDouble().Should().BeApproximately(5.0, 0.001);
        Distance(sharedGridPts[0], sharedGridPts[1]).Should().BeApproximately(20.0, 0.001);

        double gridDx = sharedGridPts[1].GetProperty("x").GetDouble() - sharedGridPts[0].GetProperty("x").GetDouble();
        double gridDy = sharedGridPts[1].GetProperty("y").GetDouble() - sharedGridPts[0].GetProperty("y").GetDouble();
        gridDx.Should().BeApproximately(20.0 * Math.Cos(Math.PI / 6.0), 0.002);
        Math.Abs(gridDy).Should().BeApproximately(20.0 * Math.Sin(Math.PI / 6.0), 0.002);
    }

    private static double Distance(JsonElement a, JsonElement b)
    {
        double dx = b.GetProperty("x").GetDouble() - a.GetProperty("x").GetDouble();
        double dy = b.GetProperty("y").GetDouble() - a.GetProperty("y").GetDouble();
        double dz = b.GetProperty("z").GetDouble() - a.GetProperty("z").GetDouble();
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    private static async Task<(long Id, string UniqueId, string Mark)[]> ListTestWallsAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        using ClientSession devSession = await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        using JsonDocument emptyParams = JsonDocument.Parse("{}");
        JsonElement result = await devSession.Connection.SendRequestAsync(ListTestWallsMethod, emptyParams.RootElement, TestContext.Current.CancellationToken);
        return result.GetProperty("walls")
            .EnumerateArray()
            .Select(w => (
                w.GetProperty("id").GetInt64(),
                w.GetProperty("uniqueId").GetString()!,
                w.GetProperty("mark").GetString()!))
            .ToArray();
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static Task<McpClient> StartServerAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
