// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// <c>capture_view</c> framed on elements or a box, on <c>BIMproxy-Test-Building.rvt</c>: the frame is the box
/// plus the margin, the pixel is smaller than for the whole view, the view is unchanged afterwards, hidden elements are
/// named, and no canary written in a tag inside the frame is readable in the image.
/// </summary>
public sealed class CaptureFramingInRevitTests
{
    private const double Margin = 0.5;
    private const double Tolerance = 0.02;
    private static readonly string[] CanaryFragments = ["canar", "example.com", "bimproxy-test"];

    [Fact]
    public async Task A_plan_framed_on_a_room_shows_that_room_plus_the_margin_and_is_left_unchanged()
    {
        await using McpClient client = await StartServerAsync();
        (long planId, _) = await RequireBuildingAsync(client);
        (long roomId, double[] min, double[] max) = (await RoomsOnLevelOneAsync(client)).First();
        JsonElement settingsBefore = await ViewSettingsAsync(client, planId);

        JsonElement whole = (await CaptureAsync(client, new() { ["viewId"] = planId })).Json.GetProperty("data");
        (JsonElement framedJson, byte[] image) = await CaptureAsync(client, new() { ["viewId"] = planId, ["elementIds"] = new[] { roomId } });
        JsonElement framed = framedJson.GetProperty("data");

        whole.TryGetProperty("frame", out _).Should().BeFalse("a whole view has no frame");
        JsonElement frame = framed.GetProperty("frame");
        AssertPoint(frame.GetProperty("min"), min.Select(v => v - Margin));
        AssertPoint(frame.GetProperty("max"), max.Select(v => v + Margin));
        double framedPixel = framed.GetProperty("metresPerPixel").GetDouble();
        framedPixel.Should().BeGreaterThan(0).And.BeLessThan(whole.GetProperty("metresPerPixel").GetDouble(), "the frame is smaller than the whole plan");
        framedPixel.Should().BeApproximately((max[0] - min[0] + 2 * Margin) / framed.GetProperty("image").GetProperty("width").GetInt32(), framedPixel * 0.35, "one pixel is the frame width over the image width");
        framedJson.GetProperty("warnings").GetArrayLength().Should().Be(0);
        AssertNoReadableCanary(image);

        (await ViewSettingsAsync(client, planId)).GetRawText().Should().Be(settingsBefore.GetRawText(), "framing is rolled back: crop unchanged");
    }

    [Fact]
    public async Task A_plan_framed_on_a_box_reports_that_box_as_its_frame()
    {
        await using McpClient client = await StartServerAsync();
        (long planId, _) = await RequireBuildingAsync(client);

        JsonElement data = (await CaptureAsync(client, new()
        {
            ["viewId"] = planId,
            ["box"] = new Dictionary<string, object?> { ["min"] = new[] { 2.0, 2.0, 3.0 }, ["max"] = new[] { 8.0, 6.0, 5.0 } },
        })).Json.GetProperty("data");

        AssertPoint(data.GetProperty("frame").GetProperty("min"), [2.0, 2.0, 3.0]);
        AssertPoint(data.GetProperty("frame").GetProperty("max"), [8.0, 6.0, 5.0]);
    }

    [Fact]
    public async Task Elements_hidden_in_the_view_are_named_in_a_warning_and_the_capture_is_still_made()
    {
        await using McpClient client = await StartServerAsync();
        (_, long roofPlanId) = await RequireBuildingAsync(client);
        long groundWall = await FirstWallAsync(client);
        long[] groundWalls = [groundWall];

        // A wall of the ground floor is below the view range of the roof plan.
        (JsonElement json, byte[] image) = await CaptureAsync(client, new() { ["viewId"] = roofPlanId, ["elementIds"] = groundWalls });

        image.Length.Should().BeGreaterThan(100, "the capture is still made (an empty frame compresses to a few hundred bytes)");
        JsonElement warning = json.GetProperty("warnings").EnumerateArray().Single(w => w.GetProperty("code").GetString() == "not_visible_in_view");
        warning.GetProperty("elementIds").EnumerateArray().Select(i => i.GetInt64()).Should().Equal(groundWalls);
    }

    [Fact]
    public async Task A_section_framed_on_a_wall_and_a_3d_view_framed_on_two_elements_are_left_unchanged()
    {
        await using McpClient client = await StartServerAsync();
        _ = await RequireBuildingAsync(client);
        long[] walls = await WallsAsync(client, 2);
        (_, double[] wallMin, double[] wallMax) = (walls[0], await WallBoxAsync(client, walls[0], "min"), await WallBoxAsync(client, walls[0], "max"));
        var created = new List<long>();
        try
        {
            long sectionId = await CreatePermanentViewAsync(client, "create_section", new() { ["ids"] = new[] { walls[0] }, ["permanent"] = true }, created);
            JsonElement sectionBefore = await ViewSettingsAsync(client, sectionId);
            JsonElement sectionData = (await CaptureAsync(client, new() { ["viewId"] = sectionId, ["elementIds"] = new[] { walls[0] } })).Json.GetProperty("data");
            sectionData.GetProperty("metresPerPixel").GetDouble().Should().BeGreaterThan(0);
            AssertPoint(sectionData.GetProperty("frame").GetProperty("min"), wallMin.Select(v => v - Margin));
            AssertPoint(sectionData.GetProperty("frame").GetProperty("max"), wallMax.Select(v => v + Margin));
            (await ViewSettingsAsync(client, sectionId)).GetRawText().Should().Be(sectionBefore.GetRawText(), "the section keeps its crop");

            long threeDId = await CreatePermanentViewAsync(client, "create_3d_view_with_section_box", new() { ["ids"] = walls, ["margin"] = 5.0, ["permanent"] = true }, created);
            JsonElement threeDBefore = await ViewSettingsAsync(client, threeDId);
            JsonElement threeD = (await CaptureAsync(client, new() { ["viewId"] = threeDId, ["elementIds"] = walls })).Json.GetProperty("data");
            Point(threeD.GetProperty("frame").GetProperty("min"))[0].Should().BeLessThanOrEqualTo(wallMin[0] - Margin + Tolerance, "the frame holds the first wall plus the margin");
            threeD.TryGetProperty("metresPerPixel", out _).Should().BeFalse("a 3D view has no fixed scale");
            (await ViewSettingsAsync(client, threeDId)).GetRawText().Should().Be(threeDBefore.GetRawText(), "the section box is unchanged");
        }
        finally
        {
            foreach (long id in created)
            {
                _ = await client.CallToolRoutedAsync("delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { id }, ["confirm"] = true }, cancellationToken: TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task A_canary_written_in_a_tag_inside_the_frame_is_masked_or_covered()
    {
        await using McpClient client = await StartServerAsync();
        (long planId, _) = await RequireBuildingAsync(client);
        var undo = new List<string>();
        try
        {
            // Every room tag of the plan carries a room name ("Room Canary Tower"); a text note adds a second canary.
            JsonElement tags = await CallAsync(client, "tag_elements", new() { ["viewId"] = planId, ["category"] = "OST_Rooms", ["idempotencyKey"] = Key("tags") });
            undo.Add(tags.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            (long roomId, double[] min, double[] max) = (await RoomsOnLevelOneAsync(client)).Last();
            JsonElement note = await CallAsync(client, "create_text_note", new()
            {
                ["viewId"] = planId,
                ["text"] = "Canary Tower",
                ["position"] = new Dictionary<string, object?> { ["x"] = (min[0] + max[0]) / 2, ["y"] = (min[1] + max[1]) / 2 },
                ["idempotencyKey"] = Key("note"),
            });
            undo.Add(note.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);

            (JsonElement json, byte[] image) = await CaptureAsync(client, new() { ["viewId"] = planId, ["elementIds"] = new[] { roomId }, ["width"] = 2048 });

            JsonElement data = json.GetProperty("data");
            data.GetProperty("masked").EnumerateArray().Select(m => m.GetString()).Should().Contain("annotations");
            data.GetProperty("ocr").GetProperty("status").GetString().Should().BeOneOf("passed", "redacted");
            json.GetProperty("privacy").GetString().Should().Be("protected");
            json.GetRawText().Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");
            AssertNoReadableCanary(image);
        }
        finally
        {
            for (int i = undo.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = undo[i], ["idempotencyKey"] = Key("undo" + i) }, cancellationToken: TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task Elements_and_a_box_together_are_refused_and_nothing_is_captured()
    {
        await using McpClient client = await StartServerAsync();
        (long planId, _) = await RequireBuildingAsync(client);

        CallToolResult result = await client.CallToolRoutedAsync("capture_view", new Dictionary<string, object?>
        {
            ["viewId"] = planId,
            ["elementIds"] = new[] { await FirstWallAsync(client) },
            ["box"] = new Dictionary<string, object?> { ["min"] = new[] { 0.0, 0.0, 0.0 }, ["max"] = new[] { 1.0, 1.0, 1.0 } },
        }, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.Content.OfType<ImageContentBlock>().Should().BeEmpty();
        using JsonDocument error = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        error.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_arguments");
    }

    private static double[] Point(JsonElement point) =>
        [point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), point.GetProperty("z").GetDouble()];

    private static void AssertPoint(JsonElement actual, IEnumerable<double> expected)
    {
        double[] want = [.. expected];
        double[] got = Point(actual);
        for (int i = 0; i < 3; i++)
        {
            got[i].Should().BeApproximately(want[i], Tolerance, "axis " + i);
        }
    }

    private static string Key(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    // The plans of B L01 and B Roof of BIMproxy-Test-Building.rvt; skipped on any other model.
    private static async Task<(long Level1Plan, long RoofPlan)> RequireBuildingAsync(McpClient client)
    {
        JsonElement levels = await CallAsync(client, "list_levels", new());
        JsonElement[] items = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            items.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");
        JsonElement plans = await CallAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        long PlanOf(JsonElement level) => plans.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(v => v.TryGetProperty("level", out JsonElement l) && l.GetProperty("id").GetInt64() == level.GetProperty("element").GetProperty("id").GetInt64())
            .GetProperty("element").GetProperty("id").GetInt64();
        return (PlanOf(items[1]), PlanOf(items[2]));
    }

    private static async Task<List<(long Id, double[] Min, double[] Max)>> RoomsOnLevelOneAsync(McpClient client)
    {
        JsonElement rooms = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Rooms" }, ["fields"] = new[] { "boundingBox" }, ["limit"] = 50 });
        List<(long, double[], double[])> found = [.. rooms.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(r => (r.GetProperty("element").GetProperty("id").GetInt64(), Numbers(r.GetProperty("boundingBox").GetProperty("min")), Numbers(r.GetProperty("boundingBox").GetProperty("max"))))
            .Where(r => Math.Abs(r.Item2[2] - 3.2) < 0.6)
            .OrderBy(r => r.Item1)];
        found.Should().NotBeEmpty("B L01 has rooms");
        return found;
    }

    private static double[] Numbers(JsonElement array) => [.. array.EnumerateArray().Select(v => v.GetDouble())];

    private static async Task<long[]> WallsAsync(McpClient client, int count)
    {
        JsonElement walls = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = count, ["fields"] = Array.Empty<string>() });
        long[] ids = [.. walls.GetProperty("data").GetProperty("items").EnumerateArray().Select(w => w.GetProperty("element").GetProperty("id").GetInt64())];
        ids.Length.Should().Be(count);
        return ids;
    }

    private static async Task<long> FirstWallAsync(McpClient client) => (await WallsAsync(client, 1))[0];

    private static async Task<double[]> WallBoxAsync(McpClient client, long id, string corner)
    {
        JsonElement wall = await CallAsync(client, "get_element_geometry", new() { ["ids"] = new[] { id } });
        JsonElement point = wall.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box").GetProperty(corner);
        return [point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), point.GetProperty("z").GetDouble()];
    }

    private static async Task<long> CreatePermanentViewAsync(McpClient client, string tool, Dictionary<string, object?> arguments, List<long> created)
    {
        arguments["idempotencyKey"] = Key(tool);
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().First().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        long id = document.RootElement.GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();
        created.Add(id);
        return id;
    }

    private static async Task<JsonElement> ViewSettingsAsync(McpClient client, long viewId)
    {
        JsonElement settings = await CallAsync(client, "get_view_settings", new() { ["viewId"] = viewId });
        JsonElement data = settings.GetProperty("data");
        // Crop and section box only: the rest (name, filters) is not what framing could touch.
        using JsonDocument state = JsonDocument.Parse(
            "{\"crop\":" + (data.TryGetProperty("crop", out JsonElement crop) ? crop.GetRawText() : "null") +
            ",\"sectionBox\":" + (data.TryGetProperty("sectionBox", out JsonElement box) ? box.GetRawText() : "null") + "}");
        return state.RootElement.Clone();
    }

    private static async Task<(JsonElement Json, byte[] Image)> CaptureAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync("capture_view", arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().First().Text;
        result.IsError.Should().NotBe(true, text);
        byte[] image = result.Content.OfType<ImageContentBlock>().Single().DecodedData.ToArray();
        using JsonDocument document = JsonDocument.Parse(text);
        return (document.RootElement.Clone(), image);
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().First().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static void AssertNoReadableCanary(byte[] image)
    {
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Autodesk", "Revit", "Addins", "2027", "BIMproxy", "ocr", "BIMproxy.Ocr.exe");
        Assert.SkipUnless(File.Exists(exe), "The OCR helper is deployed with scripts/deploy.ps1.");
        string path = Path.Combine(TestInstance.OutputFolder, "bimproxy-framing-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, image);
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe, "\"" + path + "\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.Should().Be(0);
            foreach (string fragment in CanaryFragments)
            {
                output.Should().NotContainEquivalentOf(fragment, "no canary may be readable in an image sent to the AI");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
