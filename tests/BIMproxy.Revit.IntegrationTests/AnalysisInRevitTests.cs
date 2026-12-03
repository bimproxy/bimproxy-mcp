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
/// Revit 2027 integration tests for toolset <c>analysis</c> on <c>BIMproxy-Test-Building.rvt</c>: a test wall that
/// overlaps an existing wall clashes with it, a far wall does not, volume queries find the test wall, the distance between two
/// parallel test walls equals their gap, a ray hits a wall, the statistics match <c>query_elements</c>. Every created wall is
/// undone. Names are read from the (French) model, never hardcoded.
/// </summary>
public sealed class AnalysisInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const long WallsCategoryId = -2000011;
    private const double Far = 800;

    [Fact]
    public async Task Clashes_volume_distance_ray_statistics_and_audit_leave_the_model_unchanged()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        // An existing wall on the first level that has one, with its box.
        JsonElement levels = await CallAsync(client, "list_levels", new());
        long? levelId = null;
        JsonElement existing = default;
        foreach (JsonElement level in levels.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            long id = level.GetProperty("element").GetProperty("id").GetInt64();
            JsonElement walls = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["levelId"] = id, ["limit"] = 1 });
            if (walls.GetProperty("data").GetProperty("items").GetArrayLength() > 0)
            {
                levelId = id;
                existing = walls.GetProperty("data").GetProperty("items")[0].Clone();
                break;
            }
        }

        Assert.SkipUnless(levelId is not null, "Requires BIMproxy-Test-Building.rvt (a wall on a level).");
        await SaveAsync(dev);
        long wall = existing.GetProperty("element").GetProperty("id").GetInt64();
        long wallType = existing.GetProperty("typeId").GetInt64();
        (double[] min, double[] max) box = await BoxAsync(client, wall);
        bool alongX = box.max[0] - box.min[0] >= box.max[1] - box.min[1];
        double midY = (box.min[1] + box.max[1]) / 2;
        double midX = (box.min[0] + box.max[0]) / 2;
        double[][] overlapPoints = alongX
            ? [[box.min[0] + 0.5, midY], [box.max[0] - 0.5, midY]]
            : [[midX, box.min[1] + 0.5], [midX, box.max[1] - 0.5]];

        var created = new List<JsonElement>();
        JsonElement statsBefore = await CallAsync(client, "run_tool", Gateway("model_statistics", new() { ["top"] = 500 }));
        int wallsBefore = StatisticsCount(statsBefore, WallsCategoryId);
        try
        {
            // Test walls: one overlapping the existing wall, two parallel ones far away (gap 3 m between their axes), one lone far wall.
            JsonElement overlap = await CreateWallAsync(client, overlapPoints, wallType, levelId!.Value);
            created.Add(overlap);
            long overlapId = WallId(overlap);
            JsonElement parallelOne = await CreateWallAsync(client, [[Far, Far], [Far + 5, Far]], wallType, levelId.Value);
            created.Add(parallelOne);
            JsonElement parallelTwo = await CreateWallAsync(client, [[Far, Far + 3], [Far + 5, Far + 3]], wallType, levelId.Value);
            created.Add(parallelTwo);
            JsonElement lone = await CreateWallAsync(client, [[-Far, -Far], [-Far + 5, -Far]], wallType, levelId.Value);
            created.Add(lone);
            long one = WallId(parallelOne);
            long two = WallId(parallelTwo);
            long far = WallId(lone);

            // 1. Clashes: the overlapping wall clashes with the existing one, the far wall with nothing.
            JsonElement clashes = await ReadAsync(client, "find_clashes", new() { ["a"] = new Dictionary<string, object?> { ["ids"] = new[] { overlapId } }, ["b"] = new Dictionary<string, object?> { ["ids"] = new[] { wall } } });
            clashes.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThan(0);
            JsonElement pair = clashes.GetProperty("data").GetProperty("items")[0];
            pair.GetProperty("volumeM3").GetDouble().Should().BeGreaterThan(0);
            pair.GetProperty("point").GetArrayLength().Should().Be(3);
            JsonElement none = await ReadAsync(client, "find_clashes", new() { ["a"] = new Dictionary<string, object?> { ["ids"] = new[] { far } }, ["b"] = new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" }, ["levelId"] = levelId } });
            none.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(0);
            JsonElement inside = await ReadAsync(client, "find_clashes", new() { ["a"] = new Dictionary<string, object?> { ["ids"] = new[] { overlapId, wall, far } } });
            inside.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThan(0);

            (double[] min, double[] max) farBox = await BoxAsync(client, far);
            double farZ = (farBox.min[2] + farBox.max[2]) / 2;

            // 2. Volume queries find the far test wall, by box and by sphere, and nothing else around it.
            JsonElement boxHits = await ReadAsync(client, "find_elements_in_volume", new() { ["min"] = new[] { -Far - 1, -Far - 1, -10.0 }, ["max"] = new[] { -Far + 6, -Far + 1, 50.0 } });
            Ids(boxHits).Should().Equal(far);
            JsonElement sphereHits = await ReadAsync(client, "find_elements_in_volume", new() { ["center"] = new[] { -Far + 2.5, -Far, farZ }, ["radius"] = 2.0, ["categories"] = new[] { "OST_Walls" }, ["precise"] = true });
            Ids(sphereHits).Should().Equal(far);

            // 3. Distance between the two parallel walls equals the gap between their boxes.
            (double[] min, double[] max) boxOne = await BoxAsync(client, one);
            (double[] min, double[] max) boxTwo = await BoxAsync(client, two);
            double gap = boxTwo.min[1] - boxOne.max[1];
            JsonElement distance = await ReadAsync(client, "measure", new() { ["kind"] = "distance", ["ids"] = new[] { one, two } });
            distance.GetProperty("data").GetProperty("distanceM").GetDouble().Should().BeApproximately(gap, 0.01);
            distance.GetProperty("data").GetProperty("method").GetString().Should().BeOneOf("vertex_to_face", "edge_to_edge");
            JsonElement pointDistance = await ReadAsync(client, "measure", new() { ["kind"] = "distance", ["points"] = new[] { new[] { 0.0, 0.0, 0.0 }, new[] { 3.0, 4.0, 0.0 } } });
            pointDistance.GetProperty("data").GetProperty("distanceM").GetDouble().Should().BeApproximately(5.0, 0.0001);

            // 4. Centroid, area and volume of the far wall; projection of a point on it.
            JsonElement centroid = await ReadAsync(client, "measure", new() { ["kind"] = "box_centroid", ["ids"] = new[] { far } });
            centroid.GetProperty("data").GetProperty("elements")[0].GetProperty("centroid").GetArrayLength().Should().Be(3);
            JsonElement areaVolume = await ReadAsync(client, "measure", new() { ["kind"] = "area_volume", ["ids"] = new[] { far } });
            areaVolume.GetProperty("data").GetProperty("elements")[0].GetProperty("volumeM3").GetDouble().Should().BeGreaterThan(0);
            JsonElement projected = await ReadAsync(client, "measure", new() { ["kind"] = "project_point", ["ids"] = new[] { far }, ["points"] = new[] { new[] { -Far + 2.5, -Far + 2, farZ } } });
            projected.GetProperty("data").GetProperty("distanceM").GetDouble().Should().BeGreaterThan(1);

            // 5. A ray looking down on the far wall hits it (the ray needs a 3D view; without one the call is a clear error).
            CallToolResult ray = await client.CallToolRoutedAsync("run_tool", Gateway("measure", new() { ["kind"] = "ray", ["origin"] = new[] { -Far + 2.5, -Far, farBox.max[2] + 10 }, ["direction"] = new[] { 0.0, 0.0, -1.0 }, ["categories"] = new[] { "OST_Walls" } }), cancellationToken: Ct);
            if (ray.IsError != true)
            {
                using JsonDocument rayDocument = JsonDocument.Parse(Text(ray));
                rayDocument.RootElement.GetProperty("data").GetProperty("hits").EnumerateArray()
                    .Should().Contain(hit => hit.GetProperty("element").GetProperty("id").GetInt64() == far);
            }

            // 6. Statistics count one wall more per created wall, and match query_elements.
            JsonElement statsAfter = await CallAsync(client, "run_tool", Gateway("model_statistics", new() { ["top"] = 500, ["geometryComplexity"] = true }));
            StatisticsCount(statsAfter, WallsCategoryId).Should().Be(wallsBefore + 4);
            JsonElement query = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1 });
            StatisticsCount(statsAfter, WallsCategoryId).Should().Be(query.GetProperty("data").GetProperty("totalCount").GetInt32());
            statsAfter.GetProperty("data").GetProperty("complexity").GetArrayLength().Should().BeGreaterThan(0);

            // 7. The family audit totals are consistent with the families of the model.
            JsonElement audit = await ReadAsync(client, "audit_families", new() { ["top"] = 500, ["sort"] = "types" });
            JsonElement auditData = audit.GetProperty("data");
            auditData.GetProperty("items").GetArrayLength().Should().BeLessThanOrEqualTo(auditData.GetProperty("familyCount").GetInt32());
            auditData.GetProperty("typeCount").GetInt32().Should().BeGreaterThanOrEqualTo(0);
            auditData.GetProperty("unusedTypeCount").GetInt32().Should().BeInRange(0, auditData.GetProperty("typeCount").GetInt32());
        }
        finally
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(created[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }

        JsonElement statsEnd = await CallAsync(client, "run_tool", Gateway("model_statistics", new() { ["top"] = 500 }));
        StatisticsCount(statsEnd, WallsCategoryId).Should().Be(wallsBefore, "every test wall is undone");
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static long WallId(JsonElement write) => write.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();

    private static long[] Ids(JsonElement page) =>
        page.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();

    private static int StatisticsCount(JsonElement statistics, long categoryId)
    {
        JsonElement data = statistics.GetProperty("data");
        if (data.TryGetProperty("data", out JsonElement inner))
        {
            data = inner;
        }

        JsonElement entry = data.GetProperty("byCategory").EnumerateArray().Single(c => c.GetProperty("id").GetInt64() == categoryId);
        return entry.GetProperty("count").GetInt32();
    }

    private static Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_tool", Gateway(tool, arguments));

    private static async Task<JsonElement> CreateWallAsync(McpClient client, double[][] points, long typeId, long levelId) =>
        await CallAsync(client, "create_wall", new()
        {
            ["points"] = points,
            ["typeId"] = typeId,
            ["baseLevelId"] = levelId,
            ["height"] = 3.0,
            ["idempotencyKey"] = Key("wall"),
        });

    private static async Task<(double[] Min, double[] Max)> BoxAsync(McpClient client, long id)
    {
        JsonElement geometry = await CallAsync(client, "get_element_geometry", new() { ["ids"] = new[] { id } });
        JsonElement box = geometry.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box");
        return (Point(box.GetProperty("min")), Point(box.GetProperty("max")));
    }

    private static double[] Point(JsonElement point) =>
        [point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), point.GetProperty("z").GetDouble()];

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, Ct);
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
        return McpClient.CreateAsync(transport, cancellationToken: Ct);
    }
}
