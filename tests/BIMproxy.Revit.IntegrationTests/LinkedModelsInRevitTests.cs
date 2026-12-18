// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests of the elements of linked models on <c>BIMproxy-Test-Building.rvt</c>: a copy of a test model is
/// linked from a temporary allowed folder, read with <c>linkInstanceId</c> in host coordinates (also after the link is rotated
/// and moved), clashed against a host wall drawn on one of its walls, refused by a write tool, then unloaded and removed. The
/// model ends as it started.
/// </summary>
public sealed class LinkedModelsInRevitTests
{
    private const double Tolerance = 0.002;

    [Fact]
    public async Task Elements_of_a_link_are_read_and_clashed_in_host_coordinates_and_never_written()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long levelId = await SkipUnlessBuildingAsync(client);
        string? plateau = FindModel("BIMproxy-Test-Plateau.rvt");
        Assert.SkipUnless(plateau is not null, "Requires tests/models/BIMproxy-Test-Plateau.rvt.");

        string folder = NewFolder();
        File.Copy(plateau!, Path.Combine(folder, "Maquette-Plateau.rvt"));
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"liens\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":false}]");
        await SaveAsync(dev);
        long? linkType = null;
        var undos = new List<string>();

        try
        {
            (long instance, long type) = await LinkAsync(client, "Maquette-Plateau.rvt");
            linkType = type;

            // 1. Every element of the link is marked with its instance; the same id read in the host is another element.
            JsonElement[] walls = await LinkWallsAsync(client, instance);
            walls.Should().NotBeEmpty("the Plateau model has walls");
            walls.Should().OnlyContain(w => w.GetProperty("linkInstanceId").GetInt64() == instance);
            JsonElement wall = walls.First(w => w.TryGetProperty("location", out JsonElement l) && l.GetProperty("kind").GetString() == "curve");
            long wallId = wall.GetProperty("element").GetProperty("id").GetInt64();
            string wallUniqueId = wall.GetProperty("element").GetProperty("uniqueId").GetString()!;

            JsonElement linked = await CallJsonAsync(client, "get_element", new() { ["ids"] = new[] { wallId }, ["linkInstanceId"] = instance });
            JsonElement info = linked.GetProperty("data").GetProperty("elements").EnumerateArray().Single();
            info.GetProperty("element").GetProperty("uniqueId").GetString().Should().Be(wallUniqueId);
            info.GetProperty("linkInstanceId").GetInt64().Should().Be(instance);
            JsonElement host = await CallJsonAsync(client, "get_element", new() { ["ids"] = new[] { wallId } });
            foreach (JsonElement other in host.GetProperty("data").GetProperty("elements").EnumerateArray())
            {
                other.GetProperty("element").GetProperty("uniqueId").GetString().Should().NotBe(wallUniqueId);
                other.TryGetProperty("linkInstanceId", out _).Should().BeFalse();
            }

            JsonElement parameters = await CallJsonAsync(client, "get_parameters", new() { ["id"] = wallId, ["parameters"] = new[] { "CURVE_ELEM_LENGTH" }, ["linkInstanceId"] = instance });
            parameters.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(1);

            // 2. Rotate the link by 30 degrees around the origin and move it by (4, 2) m: the wall follows in host coordinates.
            (double[] start, double[] end) = Line(wall);
            undos.Add(UndoId(await WriteJsonAsync(client, "modify_elements", new() { ["ids"] = new[] { instance }, ["operation"] = "rotate", ["center"] = new[] { 0.0, 0.0 }, ["angle"] = 30.0 })));
            undos.Add(UndoId(await WriteJsonAsync(client, "modify_elements", new() { ["ids"] = new[] { instance }, ["operation"] = "move", ["vector"] = new[] { 4.0, 2.0 } })));
            JsonElement placed = (await LinkWallsAsync(client, instance)).Single(w => w.GetProperty("element").GetProperty("id").GetInt64() == wallId);
            (double[] placedStart, double[] placedEnd) = Line(placed);
            AssertPoint(placedStart, Place(start));
            AssertPoint(placedEnd, Place(end));

            JsonElement geometry = await CallJsonAsync(client, "get_element_geometry", new() { ["ids"] = new[] { wallId }, ["detail"] = "location", ["linkInstanceId"] = instance });
            JsonElement geometryItem = geometry.GetProperty("data").GetProperty("elements")[0];
            geometryItem.GetProperty("linkInstanceId").GetInt64().Should().Be(instance);
            JsonElement first = geometryItem.GetProperty("geometry").GetProperty("location").GetProperty("curve").GetProperty("points")[0];
            AssertPoint([first.GetProperty("x").GetDouble(), first.GetProperty("y").GetDouble(), first.GetProperty("z").GetDouble()], placedStart);

            // 3. A host box around the placed wall finds it in the link.
            double[] middle = [(placedStart[0] + placedEnd[0]) / 2, (placedStart[1] + placedEnd[1]) / 2];
            JsonElement inBox = await CallJsonAsync(client, "query_elements", new()
            {
                ["categories"] = new[] { "OST_Walls" },
                ["boundingBox"] = new Dictionary<string, object?> { ["min"] = new[] { middle[0] - 0.2, middle[1] - 0.2, -50.0 }, ["max"] = new[] { middle[0] + 0.2, middle[1] + 0.2, 50.0 } },
                ["fields"] = Array.Empty<string>(),
                ["linkInstanceId"] = instance,
            });
            inBox.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).Should().Contain(wallId);

            // 4. A host wall drawn on the placed wall, high enough for every level of the link, clashes with it from either side.
            JsonElement created = await CallJsonAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { placedStart[0], placedStart[1] }, new[] { placedEnd[0], placedEnd[1] } },
                ["baseLevelId"] = levelId,
                ["height"] = 12.0,
                ["typeId"] = 1740L,
                ["idempotencyKey"] = Key("link-clash-wall"),
            });
            undos.Add(UndoId(created));
            long hostWall = created.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();

            JsonElement clashes = await ReadJsonAsync(client, "find_clashes", new()
            {
                ["a"] = new Dictionary<string, object?> { ["ids"] = new[] { hostWall } },
                ["b"] = new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" }, ["linkInstanceId"] = instance },
            });
            JsonElement clash = clashes.GetProperty("data").GetProperty("items").EnumerateArray().Single(c => c.GetProperty("b").GetProperty("id").GetInt64() == wallId);
            clash.TryGetProperty("linkInstanceIdA", out _).Should().BeFalse();
            clash.GetProperty("linkInstanceIdB").GetInt64().Should().Be(instance);
            double[] point = clash.GetProperty("point").EnumerateArray().Select(v => v.GetDouble()).ToArray();
            Math.Abs(point[0] - middle[0]).Should().BeLessThan(0.5);
            Math.Abs(point[1] - middle[1]).Should().BeLessThan(0.5);

            JsonElement reversed = await ReadJsonAsync(client, "find_clashes", new()
            {
                ["a"] = new Dictionary<string, object?> { ["ids"] = new[] { wallId }, ["linkInstanceId"] = instance },
                ["b"] = new Dictionary<string, object?> { ["ids"] = new[] { hostWall } },
            });
            JsonElement reversedClash = reversed.GetProperty("data").GetProperty("items").EnumerateArray().Single();
            reversedClash.GetProperty("linkInstanceIdA").GetInt64().Should().Be(instance);
            reversedClash.TryGetProperty("linkInstanceIdB", out _).Should().BeFalse();

            // 5. Write tools refuse the link argument; a host element is not a link.
            CallToolResult delete = await client.CallToolRoutedAsync("delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { wallId }, ["linkInstanceId"] = instance, ["idempotencyKey"] = Key("delete") }, cancellationToken: Ct);
            delete.IsError.Should().BeTrue();
            Text(delete).Should().Contain("invalid_arguments").And.Contain("host model only");
            (await LinkWallsAsync(client, instance)).Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).Should().Contain(wallId);

            (await ErrorAsync(client, "query_elements", new() { ["linkInstanceId"] = hostWall })).Should().Contain("invalid_arguments").And.Contain("not a Revit link instance");

            // 6. An unloaded link is a clear error.
            _ = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "unload", ["linkTypeId"] = type, ["confirm"] = true });
            (await ErrorAsync(client, "get_element", new() { ["ids"] = new[] { wallId }, ["linkInstanceId"] = instance })).Should().Contain("document_not_found").And.Contain("not loaded");
        }
        finally
        {
            await CleanUpAsync(client, dev, linkType, undos, previousFolders, folder);
        }
    }

    [Fact]
    public async Task A_linked_model_is_anonymized_with_its_own_project_values()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        _ = await SkipUnlessBuildingAsync(client);
        string? plateau = FindModel("BIMproxy-Test-Plateau.rvt");
        string? canaryFile = FindModel("BIMproxy-Test-Plateau.canaries.json");
        Assert.SkipUnless(plateau is not null && canaryFile is not null, "Requires tests/models/BIMproxy-Test-Plateau.rvt and its canaries.");
        string[] canaries = JsonSerializer.Deserialize<string[]>(File.ReadAllText(canaryFile!))!;

        string folder = NewFolder();
        File.Copy(plateau!, Path.Combine(folder, "Maquette-Plateau.rvt"));
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"liens\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":false}]");
        await SaveAsync(dev);
        long? linkType = null;

        try
        {
            (long instance, long type) = await LinkAsync(client, "Maquette-Plateau.rvt");
            linkType = type;

            // The project values of the link are known before its first read: they leave as aliases, never in clear.
            JsonElement info = await CallJsonAsync(client, "query_elements", new()
            {
                ["categories"] = new[] { "OST_ProjectInformation" },
                ["fields"] = new[] { "name", "PROJECT_NAME", "CLIENT_NAME", "PROJECT_ADDRESS", "PROJECT_AUTHOR" },
                ["linkInstanceId"] = instance,
            });
            JsonElement item = info.GetProperty("data").GetProperty("items").EnumerateArray().Single();
            long infoId = item.GetProperty("element").GetProperty("id").GetInt64();
            JsonElement parameters = await CallJsonAsync(client, "get_parameters", new() { ["id"] = infoId, ["linkInstanceId"] = instance, ["limit"] = 500 });
            JsonElement walls = await CallJsonAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["fields"] = new[] { "name", "type", "level", "ALL_MODEL_INSTANCE_COMMENTS" }, ["linkInstanceId"] = instance, ["limit"] = 500 });
            walls.GetProperty("data").GetProperty("items").GetArrayLength().Should().BePositive();

            foreach (JsonElement response in new[] { info, parameters, walls })
            {
                string raw = response.GetRawText();
                foreach (string canary in canaries)
                {
                    raw.Should().NotContainEquivalentOf(canary, "a value of the linked model's project never leaves in clear");
                }
            }

            if (info.GetProperty("privacy").GetString() == "protected")
            {
                JsonElement projectName = item.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("parameter").TryGetProperty("builtIn", out JsonElement builtIn) && builtIn.GetString() == "PROJECT_NAME");
                projectName.GetProperty("value").GetString().Should().MatchRegex("^PROJECT_[0-9]+$");
            }
        }
        finally
        {
            await CleanUpAsync(client, dev, linkType, [], previousFolders, folder);
        }
    }

    private static async Task<long> SkipUnlessBuildingAsync(McpClient client)
    {
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement? level = levels.GetProperty("data").GetProperty("items").EnumerateArray().Where(l => l.GetProperty("name").GetString() == "B L00").Select(l => (JsonElement?)l).FirstOrDefault();
        Assert.SkipUnless(level is not null, "Requires BIMproxy-Test-Building.rvt.");
        return level!.Value.GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<(long Instance, long Type)> LinkAsync(McpClient client, string file)
    {
        JsonElement linked = await WriteJsonAsync(client, "manage_links", new() { ["operation"] = "link_revit", ["folder"] = "liens", ["path"] = file, ["placement"] = "origin" });
        JsonElement data = linked.GetProperty("data").GetProperty("data");
        return (data.GetProperty("instance").GetProperty("id").GetInt64(), data.GetProperty("linkType").GetProperty("id").GetInt64());
    }

    private static async Task<JsonElement[]> LinkWallsAsync(McpClient client, long instance)
    {
        JsonElement walls = await CallJsonAsync(client, "query_elements", new()
        {
            ["categories"] = new[] { "OST_Walls" },
            ["fields"] = new[] { "name", "uniqueId", "location" },
            ["linkInstanceId"] = instance,
            ["limit"] = 500,
        });
        return walls.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
    }

    private static async Task<string> ErrorAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().BeTrue(tool + ": " + text);
        AssertNoCanary(text, tool);
        return text;
    }

    private static async Task CleanUpAsync(McpClient client, ClientSession dev, long? linkType, List<string> undos, string previousFolders, string folder)
    {
        for (int i = undos.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = undos[i], ["idempotencyKey"] = Key("cleanup-undo") }, cancellationToken: Ct);
        }

        if (linkType is not null)
        {
            _ = await client.CallToolRoutedAsync("manage_links", new Dictionary<string, object?> { ["operation"] = "remove", ["linkTypeId"] = linkType, ["confirm"] = true, ["idempotencyKey"] = Key("cleanup-link") }, cancellationToken: Ct);
        }

        _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
        await SaveAsync(dev);
        Directory.Delete(folder, recursive: true);
    }

    private static (double[] Start, double[] End) Line(JsonElement item)
    {
        JsonElement location = item.GetProperty("location");
        return (location.GetProperty("start").EnumerateArray().Select(v => v.GetDouble()).ToArray(), location.GetProperty("end").EnumerateArray().Select(v => v.GetDouble()).ToArray());
    }

    // Rotation of 30 degrees around the origin, then the move by (4, 2) m.
    private static double[] Place(double[] point)
    {
        double angle = Math.PI / 6;
        return [(point[0] * Math.Cos(angle)) - (point[1] * Math.Sin(angle)) + 4, (point[0] * Math.Sin(angle)) + (point[1] * Math.Cos(angle)) + 2, point[2]];
    }

    private static void AssertPoint(double[] actual, double[] expected)
    {
        actual[0].Should().BeApproximately(expected[0], Tolerance);
        actual[1].Should().BeApproximately(expected[1], Tolerance);
        actual[2].Should().BeApproximately(expected[2], Tolerance);
    }

    private static string NewFolder()
    {
        string folder = Path.Combine(TestInstance.OutputFolder, "bimproxy-test-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(folder);
        return folder;
    }

    private static string? FindModel(string name)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "tests", "models", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
