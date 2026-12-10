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
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests of the geometric references, on <c>BIMproxy-Test-Plateau.rvt</c> and on
/// <c>BIMproxy-Test-Plateau-Rotated.rvt</c> (every coordinate rotated by 17.3 degrees): the same body runs on whichever is open.
/// Grid B is at x = 7.2 m and grids 2 and 4 are at y = 5.4 and 16.2 m (before rotation); the rotation is read from the answer.
/// Written without Revit in the run that coded the lot: not run yet.
/// </summary>
public sealed class GeometricReferencesInRevitTests
{
    private const double ExactTolerance = 1e-9;
    private const double ReadBackTolerance = 1e-3;
    private const double RotationDegrees = 17.3;

    [Fact]
    public async Task A_wall_between_two_grid_intersections_ends_on_them_and_resolved_lists_the_points()
    {
        await using Scene scene = await Scene.OpenAsync();

        JsonElement wall = await scene.CreateWallAsync(["{\"grid\":[\"B\",\"2\"]}", "{\"grid\":[\"B\",\"4\"]}"]);

        JsonElement resolved = wall.GetProperty("data").GetProperty("resolved");
        resolved.GetArrayLength().Should().Be(2);
        double angle = Math.Abs(resolved[1].GetProperty("x").GetDouble() - resolved[0].GetProperty("x").GetDouble()) < ExactTolerance ? 0 : RotationDegrees;
        (double x, double y)[] expected = [Rotate(7.2, 5.4, angle), Rotate(7.2, 16.2, angle)];
        for (int i = 0; i < 2; i++)
        {
            resolved[i].GetProperty("x").GetDouble().Should().BeApproximately(expected[i].x, ExactTolerance);
            resolved[i].GetProperty("y").GetDouble().Should().BeApproximately(expected[i].y, ExactTolerance);
        }

        resolved[0].GetProperty("reference").GetString().Should().Contain("grid");
        JsonElement[] points = wall.GetProperty("data").GetProperty("data").GetProperty("walls")[0]
            .GetProperty("locationCurve").GetProperty("points").EnumerateArray().ToArray();
        for (int i = 0; i < 2; i++)
        {
            // The response rounds lengths: the read-back is checked to that rounding, the resolution above to 1e-9.
            points[i].GetProperty("x").GetDouble().Should().BeApproximately(expected[i].x, ReadBackTolerance);
            points[i].GetProperty("y").GetDouble().Should().BeApproximately(expected[i].y, ReadBackTolerance);
        }
    }

    [Fact]
    public async Task A_dry_run_resolves_too_and_changes_nothing()
    {
        await using Scene scene = await Scene.OpenAsync();

        JsonElement wall = await scene.CreateWallAsync(["{\"grid\":[\"B\",\"2\"]}", "{\"grid\":[\"B\",\"4\"]}"], dryRun: true, undo: false);

        wall.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
        wall.GetProperty("data").GetProperty("resolved").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task A_point_on_a_wall_starts_on_its_location_line()
    {
        await using Scene scene = await Scene.OpenAsync();
        JsonElement first = await scene.CreateWallAsync(["[3.0, 2.7]", "[9.0, 2.7]"]);
        long firstId = first.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();

        JsonElement second = await scene.CreateWallAsync(["{\"on\":" + firstId.ToString(CultureInfo.InvariantCulture) + ",\"at\":0.5}", "[6.0, 4.0]"]);

        JsonElement start = second.GetProperty("data").GetProperty("resolved")[0];
        start.GetProperty("x").GetDouble().Should().BeApproximately(6.0, ExactTolerance);
        start.GetProperty("y").GetDouble().Should().BeApproximately(2.7, ExactTolerance);
    }

    [Fact]
    public async Task Near_snaps_to_a_wall_end_twelve_centimetres_away_and_refuses_half_a_metre()
    {
        await using Scene scene = await Scene.OpenAsync();
        _ = await scene.CreateWallAsync(["[3.0, 2.7]", "[4.5, 2.7]"]);

        JsonElement snapped = await scene.CreateWallAsync(["{\"near\":[3.12, 2.7]}", "[3.0, 4.0]"]);
        JsonElement start = snapped.GetProperty("data").GetProperty("resolved")[0];
        start.GetProperty("x").GetDouble().Should().BeApproximately(3.0, ExactTolerance);
        start.GetProperty("y").GetDouble().Should().BeApproximately(2.7, ExactTolerance);

        string refused = await scene.CreateWallExpectingErrorAsync(["{\"near\":[3.5, 2.7]}", "[3.0, 4.0]"]);
        AcceptanceSupport.ErrorCode(refused).Should().Be("reference_not_found");
    }

    [Fact]
    public async Task An_unknown_grid_is_reference_not_found_with_candidates_and_nothing_changes()
    {
        await using Scene scene = await Scene.OpenAsync();
        long wallsBefore = (await AcceptanceSupport.IdsAsync(scene.Client, "OST_Walls")).Count;

        string error = await scene.CreateWallExpectingErrorAsync(["{\"grid\":[\"ZZ\",\"2\"]}", "[3.0, 4.0]"]);

        AcceptanceSupport.ErrorCode(error).Should().Be("reference_not_found");
        error.Should().Contain("grids");
        (await AcceptanceSupport.IdsAsync(scene.Client, "OST_Walls")).Count.Should().Be((int)wallsBefore);
    }

    [Fact]
    public async Task A_curved_or_mixed_form_is_invalid_arguments()
    {
        await using Scene scene = await Scene.OpenAsync();

        string mixed = await scene.CreateWallExpectingErrorAsync(["{\"grid\":[\"B\",\"2\"],\"near\":[1,1]}", "[3.0, 4.0]"]);
        string outside = await scene.CreateWallExpectingErrorAsync(["{\"on\":\"B\",\"at\":1.5}", "[3.0, 4.0]"]);

        AcceptanceSupport.ErrorCode(mixed).Should().Be("invalid_arguments");
        AcceptanceSupport.ErrorCode(outside).Should().Be("invalid_arguments");
    }

    [Fact]
    public async Task An_instance_and_a_beam_use_grid_intersections_with_an_offset()
    {
        await using Scene scene = await Scene.OpenAsync();
        long? typeId = await scene.FirstTypeAsync("OST_Furniture", "OST_Columns", "OST_StructuralColumns", "OST_GenericModel");
        Assert.SkipUnless(typeId is not null, "Requires a level-based family type in the model.");

        JsonElement placed = await scene.WriteAsync("place_instance", new()
        {
            ["typeId"] = typeId,
            ["levelId"] = scene.LevelId,
            ["point"] = JsonDocument.Parse("{\"grid\":[\"B\",\"2\"],\"offset\":[0.5,0.25]}").RootElement.Clone(),
        });

        JsonElement point = placed.GetProperty("data").GetProperty("resolved")[0];
        double angle = Math.Abs(point.GetProperty("x").GetDouble() - (7.7)) < 1.0 ? 0 : RotationDegrees;
        (double bx, double by) = Rotate(7.2, 5.4, angle);
        point.GetProperty("x").GetDouble().Should().BeApproximately(bx + 0.5, ExactTolerance);
        point.GetProperty("y").GetDouble().Should().BeApproximately(by + 0.25, ExactTolerance);

        JsonElement beam = await scene.WriteAsync("create_beam", new()
        {
            ["levelId"] = scene.LevelId,
            ["start"] = JsonDocument.Parse("{\"grid\":[\"B\",\"2\"]}").RootElement.Clone(),
            ["end"] = JsonDocument.Parse("{\"grid\":[\"B\",\"4\"]}").RootElement.Clone(),
        });
        beam.GetProperty("data").GetProperty("resolved").GetArrayLength().Should().Be(2);
        beam.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeApproximately(10.8, ReadBackTolerance);
    }

    [Fact]
    public async Task Create_column_by_grid_ids_puts_the_column_on_the_intersection()
    {
        await using Scene scene = await Scene.OpenAsync();
        JsonElement grids = await AcceptanceSupport.CallJsonAsync(scene.Client, "list_grids", new() { ["limit"] = 100 });
        JsonElement[] items = grids.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        long B = items.Single(g => g.GetProperty("name").GetString() == "B").GetProperty("element").GetProperty("id").GetInt64();
        long two = items.Single(g => g.GetProperty("name").GetString() == "2").GetProperty("element").GetProperty("id").GetInt64();
        long? typeId = await scene.FirstTypeAsync("OST_StructuralColumns");
        Assert.SkipUnless(typeId is not null, "Requires a structural column type (PM Column).");

        JsonElement created = await scene.WriteAsync("create_column", new()
        {
            ["gridIds"] = new[] { B, two },
            ["baseLevelId"] = scene.LevelId,
            ["height"] = 3.0,
            ["typeId"] = typeId,
        });

        JsonElement column = created.GetProperty("data").GetProperty("data").GetProperty("columns").EnumerateArray().Single();
        double angle = Math.Abs(column.GetProperty("x").GetDouble() - 7.2) < 1.0 ? 0 : RotationDegrees;
        (double x, double y) = Rotate(7.2, 5.4, angle);
        column.GetProperty("x").GetDouble().Should().BeApproximately(x, ReadBackTolerance);
        column.GetProperty("y").GetDouble().Should().BeApproximately(y, ReadBackTolerance);
    }

    [Fact]
    public async Task A_grid_whose_name_holds_a_canary_resolves_with_its_alias_and_no_canary_is_returned()
    {
        await using Scene scene = await Scene.OpenAsync();
        JsonElement made = await scene.WriteAsync("create_grid", new()
        {
            ["name"] = "Canary Tower",
            ["start"] = JsonDocument.Parse("[3.3, -3.0]").RootElement.Clone(),
            ["end"] = JsonDocument.Parse("[3.3, 30.0]").RootElement.Clone(),
        });
        _ = made;

        // At the Protected level the AI only ever sees the alias of the name.
        JsonElement grids = await AcceptanceSupport.CallJsonAsync(scene.Client, "list_grids", new() { ["limit"] = 100 });
        string alias = grids.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(g => g.GetProperty("name").GetString()!)
            .Single(n => n.Contains("PROJECT", StringComparison.Ordinal) || n.Contains('_', StringComparison.Ordinal));

        JsonElement wall = await scene.CreateWallAsync(["{\"grid\":[\"" + alias + "\",\"2\"]}", "[3.3, 12.0]"]);

        wall.GetProperty("data").GetProperty("resolved")[0].GetProperty("x").GetDouble().Should().NotBe(0);

        // The leak check of CallJsonAsync already ran on every response: also check an error that lists the candidates.
        string error = await scene.CreateWallExpectingErrorAsync(["{\"grid\":[\"Nope\",\"2\"]}", "[3.0, 4.0]"]);
        AcceptanceSupport.AssertNoCanary(error, "create_wall");
    }

    private static (double X, double Y) Rotate(double x, double y, double degrees)
    {
        double a = degrees * Math.PI / 180;
        return ((x * Math.Cos(a)) - (y * Math.Sin(a)), (x * Math.Sin(a)) + (y * Math.Cos(a)));
    }

    private sealed class Scene : IAsyncDisposable
    {
        private readonly ClientSession _dev;
        private readonly List<string> _undo = [];

        private Scene(McpClient client, ClientSession dev, long levelId, long wallTypeId)
        {
            Client = client;
            _dev = dev;
            LevelId = levelId;
            WallTypeId = wallTypeId;
        }

        public McpClient Client { get; }

        public long LevelId { get; }

        public long WallTypeId { get; }

        public static async Task<Scene> OpenAsync()
        {
            McpClient client = await AcceptanceSupport.StartServerAsync();
            ClientSession dev = await AcceptanceSupport.ConnectDevAsync();
            JsonElement levels = await AcceptanceSupport.CallJsonAsync(client, "list_levels", new());
            JsonElement? level = levels.GetProperty("data").GetProperty("items").EnumerateArray()
                .Where(l => l.GetProperty("name").GetString() is { } name && name.Contains("L1", StringComparison.Ordinal))
                .Cast<JsonElement?>().FirstOrDefault();
            Assert.SkipUnless(level is not null, "Requires BIMproxy-Test-Plateau.rvt or BIMproxy-Test-Plateau-Rotated.rvt (level PM L1, grids A-F and 1-5).");

            JsonElement types = await AcceptanceSupport.CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 100 });
            long wallType = types.GetProperty("data").GetProperty("items").EnumerateArray()
                .First(t => t.GetProperty("name").GetString()!.Contains("Partition", StringComparison.Ordinal))
                .GetProperty("element").GetProperty("id").GetInt64();
            return new Scene(client, dev, level!.Value.GetProperty("element").GetProperty("id").GetInt64(), wallType);
        }

        public async Task<JsonElement> CreateWallAsync(string[] points, bool dryRun = false, bool undo = true)
        {
            var arguments = new Dictionary<string, object?>
            {
                ["points"] = JsonDocument.Parse("[" + string.Join(",", points) + "]").RootElement.Clone(),
                ["typeId"] = WallTypeId,
                ["baseLevelId"] = LevelId,
                ["height"] = 3.0,
                ["dryRun"] = dryRun,
            };
            return await WriteAsync("create_wall", arguments, undo && !dryRun);
        }

        public async Task<string> CreateWallExpectingErrorAsync(string[] points)
        {
            var arguments = new Dictionary<string, object?>
            {
                ["points"] = JsonDocument.Parse("[" + string.Join(",", points) + "]").RootElement.Clone(),
                ["typeId"] = WallTypeId,
                ["baseLevelId"] = LevelId,
                ["height"] = 3.0,
                ["idempotencyKey"] = AcceptanceSupport.Key("create_wall"),
            };
            CallToolResult result = await Client.CallToolRoutedAsync("create_wall", arguments, cancellationToken: AcceptanceSupport.Ct);
            result.IsError.Should().BeTrue();
            return AcceptanceSupport.Text(result);
        }

        public async Task<JsonElement> WriteAsync(string tool, Dictionary<string, object?> arguments, bool undo = true)
        {
            arguments["idempotencyKey"] = AcceptanceSupport.Key(tool);
            CallToolResult result = await Client.CallToolRoutedAsync(tool, arguments, cancellationToken: AcceptanceSupport.Ct);
            string text = AcceptanceSupport.Text(result);
            result.IsError.Should().NotBe(true, tool + ": " + text);
            AcceptanceSupport.AssertNoCanary(text, tool);
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement write = document.RootElement.Clone();
            if (undo)
            {
                _undo.Add(AcceptanceSupport.UndoId(write));
            }

            return write;
        }

        public async Task<long?> FirstTypeAsync(params string[] categories)
        {
            foreach (string category in categories)
            {
                JsonElement types = await AcceptanceSupport.CallJsonAsync(Client, "list_types", new() { ["category"] = category, ["limit"] = 10 });
                JsonElement[] items = types.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
                if (items.Length > 0)
                {
                    return items[0].GetProperty("element").GetProperty("id").GetInt64();
                }
            }

            return null;
        }

        public async ValueTask DisposeAsync()
        {
            for (int i = _undo.Count - 1; i >= 0; i--)
            {
                CallToolResult undone = await Client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = _undo[i], ["idempotencyKey"] = AcceptanceSupport.Key("undo-" + i) },
                    cancellationToken: AcceptanceSupport.Ct);
                undone.IsError.Should().NotBe(true, AcceptanceSupport.Text(undone));
            }

            await AcceptanceSupport.SaveAsync(_dev);
            _dev.Dispose();
            await Client.DisposeAsync();
        }
    }
}
