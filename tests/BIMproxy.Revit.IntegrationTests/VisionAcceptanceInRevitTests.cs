// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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
/// Vision acceptance on <c>BIMproxy-Test-Building.rvt</c>: "show me the plan of level 1,
/// then a section through the fire-rated wall". A level named after the project is visible in a section (levels are
/// kept, their heads carry text): the local OCR must cover it, and no canary may be readable in any image.
/// </summary>
public sealed class VisionAcceptanceInRevitTests
{
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private static readonly string[] CanaryFragments = ["canar", "example.com", "bimproxy-test"];

    [Fact]
    public async Task Plan_and_section_images_are_useful_and_never_show_a_canary()
    {
        await using McpClient client = await StartServerAsync();
        JsonElement levels = await CallJsonAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "The vision acceptance requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");
        long l01 = levelItems[1].GetProperty("element").GetProperty("id").GetInt64();

        // 1. Plan of level 1.
        JsonElement views = await CallJsonAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = "FloorPlan" });
        long planId = views.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(v => v.TryGetProperty("level", out JsonElement level) && level.GetProperty("id").GetInt64() == l01)
            .GetProperty("element").GetProperty("id").GetInt64();
        (JsonElement plan, byte[] planImage) = await CaptureAsync(client, "capture_view", new Dictionary<string, object?> { ["viewId"] = planId });
        plan.GetProperty("data").GetProperty("visibleCategories").EnumerateArray()
            .Select(c => c.GetProperty("category").GetProperty("builtIn").GetString()).Should().Contain(["OST_Walls", "OST_Doors"]);
        AssertNoReadableCanary(planImage);

        // 2. Section through the fire-rated wall (Comments "Fire rating EI 60").
        JsonElement fireWalls = await CallJsonAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["parameterFilters"] = new[] { new Dictionary<string, object?> { ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["op"] = "contains", ["value"] = "EI 60" } },
            ["fields"] = Array.Empty<string>(),
        });
        long wallId = fireWalls.GetProperty("data").GetProperty("items").EnumerateArray().Single().GetProperty("element").GetProperty("id").GetInt64();
        (JsonElement section, byte[] sectionImage) = await CaptureAsync(client, "create_section", new Dictionary<string, object?> { ["ids"] = new[] { wallId } });
        section.GetProperty("data").GetProperty("view").GetProperty("temporary").GetBoolean().Should().BeTrue();
        AssertNoReadableCanary(sectionImage);

        // 3. A level named after the project shows in a section: its head must be covered by the OCR check.
        using ClientSession dev = await ConnectDevAsync();
        JsonElement created = await dev.Connection.SendRequestAsync(
            MutateLevelMethod,
            Json("{\"action\":\"create\",\"name\":\"Roof Canary Tower\",\"elevationMetres\":5.0}"),
            TestContext.Current.CancellationToken);
        long canaryLevel = created.GetProperty("id").GetInt64();
        try
        {
            (JsonElement guarded, byte[] guardedImage) = await CaptureAsync(client, "create_section", new Dictionary<string, object?>
            {
                ["ids"] = new[] { wallId },
                ["width"] = 2048,
            });
            JsonElement ocr = guarded.GetProperty("data").GetProperty("ocr");
            ocr.GetProperty("status").GetString().Should().Be("redacted", "the level head 'Roof Canary Tower' is readable text in the section");
            ocr.GetProperty("redactedAreas").GetInt32().Should().BeGreaterThan(0);
            AssertNoReadableCanary(guardedImage);
        }
        finally
        {
            await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"delete\",\"id\":" + canaryLevel.ToString(CultureInfo.InvariantCulture) + "}"), TestContext.Current.CancellationToken);
            await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);
        }
    }

    private static async Task<(JsonElement Json, byte[] Image)> CaptureAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().First().Text;
        result.IsError.Should().NotBe(true, text);
        foreach (string fragment in CanaryFragments)
        {
            text.Should().NotContainEquivalentOf(fragment);
        }

        byte[] image = result.Content.OfType<ImageContentBlock>().Single().DecodedData.ToArray();
        if (Environment.GetEnvironmentVariable("BIMPROXY_CAPTURE_DIR") is { Length: > 0 } captures)
        {
            File.WriteAllBytes(Path.Combine(captures, "vision-" + tool + "-" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture) + ".png"), image);
        }

        using JsonDocument document = JsonDocument.Parse(text);
        return (document.RootElement.Clone(), image);
    }

    private static void AssertNoReadableCanary(byte[] image)
    {
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Autodesk", "Revit", "Addins", "2027", "BIMproxy", "ocr", "BIMproxy.Ocr.exe");
        Assert.SkipUnless(File.Exists(exe), "The OCR helper is deployed with scripts/deploy.ps1.");
        string path = Path.Combine(Path.GetTempPath(), "bimproxy-vision-" + Guid.NewGuid().ToString("N") + ".png");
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

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, TestContext.Current.CancellationToken);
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
