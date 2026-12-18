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
/// Revit 2027: the operations <c>cut</c> and <c>uncut</c> of <c>modify_elements</c> on <c>BIMproxy-Test-School.rvt</c> (a toposolid
/// sloping 4 % from the lowest level elevation at x = 24, 60 x 40 m). The test elements are drawn away from the school and removed at the
/// end; the levels are found by elevation and the types by their category, never by a Revit name.
/// </summary>
public sealed class CutGeometryInRevitTests
{
    private const double ExcavationTolerance = 0.02;
    private const double RestoreTolerance = 0.005;
    private const double SlopePerMetre = 0.04;
    private const double SlopeReferenceX = 24.0;

    [Fact]
    public async Task A_toposolid_excavated_by_a_floor_loses_the_soil_above_the_floor_and_uncut_gives_it_back()
    {
        await using McpClient client = await StartServerAsync();
        (long terrain, long level, _) = await RequireSchoolTerrainAsync(client);
        var cleanup = new List<long>();
        try
        {
            // A floor 8 x 8 m on the slope, top on the level.
            JsonElement floorResponse = await CallSuccessAsync(client, "create_floor", Floor(level, Rect(26, 2, 34, 10)));
            long floor = Created(floorResponse)[0];
            cleanup.Add(floor);
            double thickness = (await VolumeAsync(client, floor)) / 64.0;
            double baseline = await VolumeAsync(client, terrain);
            double expectedDrop = 64.0 * ((SlopePerMetre * (30 - SlopeReferenceX)) + thickness);

            // Dry run: the volumes are read, nothing changes.
            JsonElement dry = await CallSuccessAsync(client, "modify_elements", Cut("cut", terrain, floor, dryRun: true));
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            JsonElement dryCut = dry.GetProperty("data").GetProperty("data").GetProperty("cut");
            dryCut.GetProperty("volumeBeforeM3").GetDouble().Should().BeApproximately(baseline, baseline * RestoreTolerance);
            (baseline - dryCut.GetProperty("volumeAfterM3").GetDouble()).Should().BeApproximately(expectedDrop, expectedDrop * ExcavationTolerance);
            (await VolumeAsync(client, terrain)).Should().BeApproximately(baseline, baseline * RestoreTolerance, "a dry run changes nothing");

            JsonElement cut = await CallSuccessAsync(client, "modify_elements", Cut("cut", terrain, floor));
            JsonElement result = cut.GetProperty("data").GetProperty("data");
            result.GetProperty("operation").GetString().Should().Be("cut");
            result.GetProperty("cut").GetProperty("cutters").EnumerateArray().Select(c => c.GetInt64()).Should().Equal(floor);
            WarningCodes(cut).Should().BeEmpty("the excavation removes soil and raises no warning");
            double after = await VolumeAsync(client, terrain);
            (baseline - after).Should().BeApproximately(expectedDrop, expectedDrop * ExcavationTolerance, "the soil above the underside of the floor is gone");
            (await WarningCountAsync(client, floor)).Should().Be(0, "the overlap of floor and toposolid is no longer in Revit's list");

            // Undo of the cut: the soil is back; cut again; uncut gives it back.
            await UndoAsync(client, cut);
            (await VolumeAsync(client, terrain)).Should().BeApproximately(baseline, baseline * RestoreTolerance);
            _ = await CallSuccessAsync(client, "modify_elements", Cut("cut", terrain, floor));
            (await VolumeAsync(client, terrain)).Should().BeApproximately(after, baseline * RestoreTolerance);

            JsonElement uncut = await CallSuccessAsync(client, "modify_elements", Cut("uncut", terrain, floor));
            uncut.GetProperty("data").GetProperty("data").GetProperty("cut").GetProperty("volumeAfterM3").GetDouble().Should().BeApproximately(baseline, baseline * RestoreTolerance);
            (await VolumeAsync(client, terrain)).Should().BeApproximately(baseline, baseline * RestoreTolerance);

            // Undo of the uncut: the excavation is back.
            await UndoAsync(client, uncut);
            (await VolumeAsync(client, terrain)).Should().BeApproximately(after, baseline * RestoreTolerance);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }

        (await VolumeAsync(client, terrain)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task One_column_cut_by_another_loses_the_overlap_and_uncut_and_undo_restore_it()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await RequireColumnsAsync(client);
        var cleanup = new List<long>();
        try
        {
            // Two walls side by side that overlap (walls that cross are joined by Revit and cannot be cut again): Revit lets a wall cut a wall (not a structural column a column).
            long first = await WallAsync(client, level, [[300, 300], [310, 300]], cleanup);
            long second = await WallAsync(client, level, [[305, 300.05], [315, 300.05]], cleanup);
            double baseline = await VolumeAsync(client, first);

            JsonElement dry = await CallSuccessAsync(client, "modify_elements", Cut("cut", first, second, dryRun: true));
            dry.GetProperty("data").GetProperty("data").GetProperty("cut").GetProperty("volumeAfterM3").GetDouble().Should().BeLessThan(baseline);
            (await VolumeAsync(client, first)).Should().BeApproximately(baseline, baseline * RestoreTolerance, "a dry run changes nothing");

            JsonElement cut = await CallSuccessAsync(client, "modify_elements", Cut("cut", first, second));
            WarningCodes(cut).Should().NotContain("cut_removed_nothing");
            JsonElement volumes = cut.GetProperty("data").GetProperty("data").GetProperty("cut");
            volumes.GetProperty("volumeBeforeM3").GetDouble().Should().BeApproximately(baseline, baseline * RestoreTolerance);
            double after = await VolumeAsync(client, first);
            after.Should().BeLessThan(baseline);
            volumes.GetProperty("volumeAfterM3").GetDouble().Should().BeApproximately(after, baseline * RestoreTolerance);

            // Cutting again is a refusal-free no-op that says so.
            JsonElement twice = await FailAsync(client, "modify_elements", Cut("cut", first, second));
            twice.GetProperty("code").GetString().Should().Be("invalid_arguments");

            await UndoAsync(client, cut);
            (await VolumeAsync(client, first)).Should().BeApproximately(baseline, baseline * RestoreTolerance);

            _ = await CallSuccessAsync(client, "modify_elements", Cut("cut", first, second));
            JsonElement uncut = await CallSuccessAsync(client, "modify_elements", Cut("uncut", first, second));
            (await VolumeAsync(client, first)).Should().BeApproximately(baseline, baseline * RestoreTolerance);
            await UndoAsync(client, uncut);
            (await VolumeAsync(client, first)).Should().BeApproximately(after, baseline * RestoreTolerance, "undo of the uncut cuts again");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_cut_by_an_element_that_does_not_touch_it_removes_nothing_and_says_so()
    {
        await using McpClient client = await StartServerAsync();
        (long level, _) = await RequireColumnsAsync(client);
        var cleanup = new List<long>();
        try
        {
            long first = await WallAsync(client, level, [[320, 300], [325, 300]], cleanup);
            long far = await WallAsync(client, level, [[340, 300], [345, 300]], cleanup);

            JsonElement cut = await CallSuccessAsync(client, "modify_elements", Cut("cut", first, far));
            WarningCodes(cut).Should().Contain("cut_removed_nothing");
            JsonElement volumes = cut.GetProperty("data").GetProperty("data").GetProperty("cut");
            volumes.GetProperty("volumeAfterM3").GetDouble().Should().Be(volumes.GetProperty("volumeBeforeM3").GetDouble());
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_pair_revit_refuses_is_named_by_its_two_ids_with_its_reason_and_nothing_changes()
    {
        await using McpClient client = await StartServerAsync();
        (long terrain, _, _) = await RequireSchoolTerrainAsync(client);
        long[] walls = await WallIdsOnLevelAsync(client);
        Assert.SkipUnless(walls.Length >= 1, "Requires a wall (the school wing).");
        (long level, long columnType) = await RequireColumnsAsync(client);
        var cleanup = new List<long>();
        try
        {
            // Revit does not let a structural column cut a structural column.
            long columnA = await ColumnAsync(client, level, columnType, 360, 300, cleanup);
            long columnB = await ColumnAsync(client, level, columnType, 360.1, 300, cleanup);
            JsonElement columnByColumn = await FailAsync(client, "modify_elements", Cut("cut", columnA, columnB));
            columnByColumn.GetProperty("code").GetString().Should().Be("invalid_arguments");
            string message = columnByColumn.GetProperty("message").GetString()!;
            message.Should().Contain(Invariant(columnA)).And.Contain(Invariant(columnB)).And.Contain("not_appropriate");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }

        double baseline = await VolumeAsync(client, terrain);
        JsonElement terrainByWall = await FailAsync(client, "modify_elements", Cut("cut", terrain, walls[0]));
        terrainByWall.GetProperty("message").GetString()!.Should().Contain(Invariant(terrain)).And.Contain(Invariant(walls[0])).And.Contain("cannot_excavate");
        (await VolumeAsync(client, terrain)).Should().BeApproximately(baseline, baseline * RestoreTolerance);

        // Fewer than two ids is refused before Revit.
        JsonElement single = await FailAsync(client, "modify_elements", new Dictionary<string, object?> { ["ids"] = new[] { terrain }, ["operation"] = "cut", ["idempotencyKey"] = NewKey("cut-single") });
        single.GetProperty("code").GetString().Should().Be("invalid_arguments");
    }

    private static Dictionary<string, object?> Cut(string operation, long target, long cutter, bool dryRun = false)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["ids"] = new[] { target, cutter },
            ["operation"] = operation,
            ["idempotencyKey"] = NewKey(operation),
        };
        if (dryRun)
        {
            arguments["dryRun"] = true;
        }

        return arguments;
    }

    private static Dictionary<string, object?> Floor(long level, double[][] outline) => new()
    {
        ["levelId"] = level,
        ["outline"] = outline,
        ["idempotencyKey"] = NewKey("cut-floor"),
    };

    private static double[][] Rect(double x0, double y0, double x1, double y1) => [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];

    private static string[] WarningCodes(JsonElement response) =>
        response.TryGetProperty("warnings", out JsonElement warnings)
            ? warnings.EnumerateArray().Select(w => w.GetProperty("code").GetString()!).Where(c => c != "model_version_not_checked").ToArray()
            : [];

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
        {
            ["callId"] = write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString(),
            ["idempotencyKey"] = NewKey("undo-cut"),
        });

    private static async Task<JsonElement> FailAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        await RearmCircuitBreakerAsync();
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        result.IsError.Should().BeTrue("the call must be refused");
        using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        return document.RootElement.GetProperty("error").Clone();
    }

    // Volume in cubic metres from the solids of the element (measure area_volume).
    private static async Task<double> VolumeAsync(McpClient client, long id)
    {
        JsonElement measured = await CallSuccessAsync(client, "measure", new Dictionary<string, object?> { ["kind"] = "area_volume", ["ids"] = new[] { id } });
        return measured.GetProperty("data").GetProperty("elements")[0].GetProperty("volumeM3").GetDouble();
    }

    private static async Task<int> WarningCountAsync(McpClient client, long id)
    {
        JsonElement warnings = await CallSuccessAsync(client, "qa_check", new Dictionary<string, object?> { ["check"] = "warnings", ["ids"] = new[] { id }, ["limit"] = 50 });
        return warnings.GetProperty("data").GetProperty("count").GetInt32();
    }

    private static async Task<long[]> WallIdsOnLevelAsync(McpClient client)
    {
        JsonElement walls = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" }, ["fields"] = Array.Empty<string>(), ["limit"] = 5 });
        return [.. walls.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64())];
    }

    // The single toposolid of the untouched school model, the lowest level and its elevation.
    private static async Task<(long Terrain, long Level, double Elevation)> RequireSchoolTerrainAsync(McpClient client)
    {
        JsonElement terrain = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Toposolid" }, ["limit"] = 5, ["fields"] = Array.Empty<string>() });
        JsonElement[] items = [.. terrain.GetProperty("data").GetProperty("items").EnumerateArray()];
        Assert.SkipUnless(items.Length == 1, "Requires the untouched BIMproxy-Test-School.rvt (one toposolid).");
        (long level, double elevation) = (await LevelsAsync(client)).Values.OrderBy(l => l.Elevation).First();
        return (items[0].GetProperty("element").GetProperty("id").GetInt64(), level, elevation);
    }

    private static async Task<(long Level, long ColumnType)> RequireColumnsAsync(McpClient client)
    {
        (long level, _) = (await LevelsAsync(client)).Values.OrderBy(l => l.Elevation).First();
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_StructuralColumns", ["limit"] = 1 });
        JsonElement items = types.GetProperty("data").GetProperty("items");
        Assert.SkipUnless(items.GetArrayLength() > 0, "Requires a structural column type in the model.");
        return (level, items[0].GetProperty("element").GetProperty("id").GetInt64());
    }

    private static async Task<long> BasicWallTypeAsync(McpClient client)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Walls", ["limit"] = 1 });
        return types.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<long> WallAsync(McpClient client, long level, double[][] points, List<long> cleanup)
    {
        JsonElement created = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
        {
            ["points"] = points,
            ["baseLevelId"] = level,
            ["typeId"] = await BasicWallTypeAsync(client),
            ["height"] = 3.0,
            ["idempotencyKey"] = NewKey("cut-wall"),
        });
        cleanup.AddRange(Created(created));
        return Created(created)[0];
    }

    private static async Task<long> ColumnAsync(McpClient client, long level, long type, double x, double y, List<long> cleanup)
    {
        JsonElement created = await CallSuccessAsync(client, "create_column", new Dictionary<string, object?>
        {
            ["points"] = new[] { new[] { x, y } },
            ["baseLevelId"] = level,
            ["height"] = 3.0,
            ["typeId"] = type,
            ["idempotencyKey"] = NewKey("cut-column"),
        });
        long id = Created(created)[0];
        cleanup.Add(id);
        return id;
    }
}
