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

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end tests of the vision tools against Revit 2027 (docs/adr/0019-vision.md): image returned after the JSON
/// envelope, masking reported, nothing left in the model, and no canary readable in the pixels (checked with the same
/// local OCR helper as the add-in).
/// </summary>
public sealed class VisionInRevitTests
{
    private static readonly string[] CanaryFragments = ["canar", "example.com", "bimproxy-test"];

    [Fact]
    public async Task Capture_view_returns_a_masked_png_of_a_floor_plan_without_changing_the_model()
    {
        await using McpClient client = await StartServerAsync();
        int viewsBefore = await CountViewsAsync(client);
        bool modifiedBefore = await IsModifiedAsync(client);
        _ = await FirstWallIdAsync(client); // a plan without walls gives a tiny image: skip on a model without walls
        long planId = await FirstViewIdAsync(client, "FloorPlan");

        CallToolResult result = await client.CallToolRoutedAsync("capture_view", new Dictionary<string, object?> { ["viewId"] = planId }, cancellationToken: TestContext.Current.CancellationToken);

        (JsonElement json, byte[] image, string mime) = Split(result);
        mime.Should().Be("image/png");
        image.Length.Should().BeGreaterThan(1000);
        JsonElement data = json.GetProperty("data");
        data.GetProperty("view").GetProperty("viewType").GetString().Should().Be("FloorPlan");
        data.GetProperty("view").GetProperty("temporary").GetBoolean().Should().BeFalse();
        data.GetProperty("image").GetProperty("width").GetInt32().Should().Be(1024);
        data.GetProperty("masked").EnumerateArray().Select(m => m.GetString()).Should().Contain("annotations");
        data.GetProperty("ocr").GetProperty("status").GetString().Should().BeOneOf("passed", "redacted");
        data.GetProperty("visibleCategories").GetArrayLength().Should().BeGreaterThan(0);
        json.GetProperty("privacy").GetString().Should().Be("protected");
        AssertNoReadableCanary(image);

        (await CountViewsAsync(client)).Should().Be(viewsBefore, "a capture never leaves a view behind");
        (await IsModifiedAsync(client)).Should().Be(modifiedBefore, "a capture is rolled back and does not modify the document");
    }

    [Fact]
    public async Task Capture_elements_and_temporary_section_of_a_wall_return_images_and_leave_nothing()
    {
        await using McpClient client = await StartServerAsync();
        int viewsBefore = await CountViewsAsync(client);
        long wallId = await FirstWallIdAsync(client);

        CallToolResult elements = await client.CallToolRoutedAsync("capture_elements", new Dictionary<string, object?> { ["ids"] = new[] { wallId }, ["direction"] = "southeast", ["width"] = 512 }, cancellationToken: TestContext.Current.CancellationToken);
        (JsonElement elementsJson, byte[] elementsImage, _) = Split(elements);
        elementsJson.GetProperty("data").GetProperty("view").GetProperty("temporary").GetBoolean().Should().BeTrue();
        elementsJson.GetProperty("data").GetProperty("direction").GetString().Should().Be("southeast");
        elementsJson.GetProperty("data").GetProperty("image").GetProperty("width").GetInt32().Should().Be(512);
        elementsJson.GetProperty("data").GetProperty("visibleCategories").EnumerateArray()
            .Select(c => c.GetProperty("category").GetProperty("builtIn").GetString()).Should().Contain("OST_Walls");
        AssertNoReadableCanary(elementsImage);

        CallToolResult section = await client.CallToolRoutedAsync("create_section", new Dictionary<string, object?> { ["ids"] = new[] { wallId } }, cancellationToken: TestContext.Current.CancellationToken);
        (JsonElement sectionJson, byte[] sectionImage, _) = Split(section);
        sectionJson.GetProperty("data").GetProperty("view").GetProperty("viewType").GetString().Should().Be("Section");
        sectionJson.GetProperty("data").GetProperty("view").GetProperty("scale").GetInt32().Should().Be(50);
        sectionJson.GetProperty("data").TryGetProperty("sectionBox", out _).Should().BeTrue();
        AssertNoReadableCanary(sectionImage);

        CallToolResult box = await client.CallToolRoutedAsync("create_3d_view_with_section_box", new Dictionary<string, object?> { ["ids"] = new[] { wallId }, ["margin"] = 2.0 }, cancellationToken: TestContext.Current.CancellationToken);
        (JsonElement boxJson, _, _) = Split(box);
        boxJson.GetProperty("data").GetProperty("view").GetProperty("viewType").GetString().Should().Be("ThreeD");

        (await CountViewsAsync(client)).Should().Be(viewsBefore, "temporary views never survive the call");
    }

    [Fact]
    public async Task Capture_sheet_hides_the_title_block()
    {
        await using McpClient client = await StartServerAsync();
        JsonElement sheets = await CallJsonAsync(client, "list_sheets", new Dictionary<string, object?>());
        JsonElement[] items = sheets.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipWhen(items.Length == 0, "This test model has no sheet.");

        CallToolResult result = await client.CallToolRoutedAsync("capture_sheet", new Dictionary<string, object?> { ["sheetId"] = items[0].GetProperty("element").GetProperty("id").GetInt64() }, cancellationToken: TestContext.Current.CancellationToken);

        (JsonElement json, byte[] image, _) = Split(result);
        json.GetProperty("data").GetProperty("view").GetProperty("viewType").GetString().Should().Be("DrawingSheet");
        json.GetProperty("data").GetProperty("masked").EnumerateArray().Select(m => m.GetString()).Should().Contain("titleBlocks");
        AssertNoReadableCanary(image);
    }

    [Fact]
    public async Task Invalid_vision_arguments_are_refused_with_actionable_errors()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult notAView = await client.CallToolRoutedAsync("capture_view", new Dictionary<string, object?> { ["viewId"] = await FirstWallIdAsync(client) }, cancellationToken: TestContext.Current.CancellationToken);
        ErrorCode(notAView).Should().Be("invalid_arguments");

        CallToolResult badWidth = await client.CallToolRoutedAsync("capture_view", new Dictionary<string, object?> { ["viewId"] = await FirstViewIdAsync(client, "FloorPlan"), ["width"] = 9000 }, cancellationToken: TestContext.Current.CancellationToken);
        ErrorCode(badWidth).Should().Be("invalid_arguments");

        CallToolResult schedule = await client.CallToolRoutedAsync("capture_view", new Dictionary<string, object?> { ["viewId"] = await FirstViewIdAsync(client, "Schedule") }, cancellationToken: TestContext.Current.CancellationToken);
        ErrorCode(schedule).Should().Be("view_not_capturable");
    }

    private static void AssertNoReadableCanary(byte[] image)
    {
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Autodesk", "Revit", "Addins", "2027", "BIMproxy", "ocr", "BIMproxy.Ocr.exe");
        Assert.SkipUnless(File.Exists(exe), "The OCR helper is deployed with scripts/deploy.ps1.");
        string path = Path.Combine(Path.GetTempPath(), "bimproxy-vision-test-" + Guid.NewGuid().ToString("N") + ".png");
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

    private static (JsonElement Json, byte[] Image, string MimeType) Split(CallToolResult result)
    {
        string text = result.Content.OfType<TextContentBlock>().First().Text;
        result.IsError.Should().NotBe(true, text);
        ImageContentBlock image = result.Content.OfType<ImageContentBlock>().Single();
        using JsonDocument document = JsonDocument.Parse(text);
        if (Environment.GetEnvironmentVariable("BIMPROXY_CAPTURE_DIR") is { Length: > 0 } captures)
        {
            string name = document.RootElement.GetProperty("data").GetProperty("view").GetProperty("viewType").GetString() + "-" + DateTime.UtcNow.Ticks;
            File.WriteAllBytes(Path.Combine(captures, name + (image.MimeType == "image/png" ? ".png" : ".jpg")), image.DecodedData.ToArray());
            File.WriteAllText(Path.Combine(captures, name + ".json"), text);
        }

        return (document.RootElement.Clone(), image.DecodedData.ToArray(), image.MimeType);
    }

    private static string ErrorCode(CallToolResult result)
    {
        result.IsError.Should().BeTrue();
        using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        return document.RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }

    private static async Task<long> FirstViewIdAsync(McpClient client, string viewType)
    {
        JsonElement views = await CallJsonAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = viewType });
        return views.GetProperty("data").GetProperty("items").EnumerateArray().First().GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<long> FirstWallIdAsync(McpClient client)
    {
        JsonElement walls = await CallJsonAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1, ["fields"] = Array.Empty<string>() });
        JsonElement[] items = walls.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipWhen(items.Length == 0, "Requires a model with walls (Levels, Offset or Building); the active model, e.g. the MEP model, has none.");
        return items[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<int> CountViewsAsync(McpClient client)
    {
        JsonElement views = await CallJsonAsync(client, "list_views", new Dictionary<string, object?> { ["limit"] = 500 });
        return views.GetProperty("data").GetProperty("items").GetArrayLength();
    }

    private static async Task<bool> IsModifiedAsync(McpClient client)
    {
        JsonElement overview = await CallJsonAsync(client, "get_model_overview", new Dictionary<string, object?>());
        return overview.GetProperty("data").GetProperty("document").GetProperty("isModified").GetBoolean();
    }

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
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
