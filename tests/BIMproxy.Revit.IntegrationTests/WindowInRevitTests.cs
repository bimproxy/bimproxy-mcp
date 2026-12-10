// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end tests in Revit 2027 for AI access switch refusal (<c>ai_access_off</c>) and restoration,
/// and off-screen PNG capture of the compact panel and expanded pages (<c>bimproxy/dev/capturePanel</c>).
/// </summary>
public sealed class WindowInRevitTests
{
    private const string SetAiAccessMethod = IpcProtocol.DevMethodPrefix + "setAiAccess";
    private const string CapturePanelMethod = IpcProtocol.DevMethodPrefix + "capturePanel";
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    [Fact]
    public async Task Ai_access_off_refuses_list_levels_and_turning_it_back_on_restores_access()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        try
        {
            JsonElement offResult = await dev.Connection.SendRequestAsync(
                SetAiAccessMethod,
                Json("{\"enabled\":false}"),
                TestContext.Current.CancellationToken);
            offResult.GetProperty("enabled").GetBoolean().Should().BeFalse();

            CallToolResult refused = await client.CallToolRoutedAsync(
                "list_levels",
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);

            refused.IsError.Should().BeTrue();
            string refusalText = refused.Content.OfType<TextContentBlock>().Single().Text;
            refusalText.Should().Contain(ErrorCodes.AiAccessOff)
                .And.Contain("AI access is turned off in Revit.")
                .And.Contain("Ask the user to turn AI access back on in the BIMproxy panel.");

            JsonElement onResult = await dev.Connection.SendRequestAsync(
                SetAiAccessMethod,
                Json("{\"enabled\":true}"),
                TestContext.Current.CancellationToken);
            onResult.GetProperty("enabled").GetBoolean().Should().BeTrue();

            CallToolResult restored = await client.CallToolRoutedAsync(
                "list_levels",
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);

            restored.IsError.Should().NotBe(true);
            restored.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("L00");
        }
        finally
        {
            await dev.Connection.SendRequestAsync(
                SetAiAccessMethod,
                Json("{\"enabled\":true}"),
                TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Capture_panel_writes_light_and_dark_pngs_at_1x_and_2x()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        // Populate realistic sample activity (successes + one structured error) before capturing.
        _ = await client.CallToolRoutedAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        _ = await client.CallToolRoutedAsync("list_views", new Dictionary<string, object?> { ["limit"] = 5 }, cancellationToken: TestContext.Current.CancellationToken);
        _ = await client.CallToolRoutedAsync("list_grids", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        _ = await client.CallToolRoutedAsync("list_levels", new Dictionary<string, object?> { ["limit"] = 0 }, cancellationToken: TestContext.Current.CancellationToken);

        string? requestedOut = Environment.GetEnvironmentVariable("BIMPROXY_CAPTURE_DIR");
        bool cleanup = string.IsNullOrWhiteSpace(requestedOut);
        string outputDir = cleanup
            ? Path.Combine(Path.GetTempPath(), "bimproxy-capture-test-" + Guid.NewGuid().ToString("N"))
            : requestedOut!;

        try
        {
            string escapedDir = JsonEncodedText.Encode(outputDir).ToString();

            // Every view in both themes and both languages, each at 100 % and 150 %: the expected count comes from the lists, not from a number.
            string[] views = ["compact", "status", "history", "settings", "settings-privacy-open", "settings-safety", "settings-expert", "settings-expert-warning", "menu", "pill-working", "pill-pending", "pill-pending-one", "pill-attention-failed", "pill-attention-blocked", "pill-attention-refused", "approval", "expert-settings", "script-approval"];
            string[] themes = ["light", "dark"];
            string[] languages = ["en", "fr"];
            int[] scales = [100, 150];
            var all = new List<JsonElement>();
            foreach (string theme in themes)
            {
                foreach (string language in languages)
                {
                    JsonElement result = await dev.Connection.SendRequestAsync(
                        CapturePanelMethod,
                        Json("{\"theme\":\"" + theme + "\",\"language\":\"" + language + "\",\"view\":\"all\",\"outputDirectory\":\"" + escapedDir + "\"}"),
                        TestContext.Current.CancellationToken);
                    all.AddRange(result.GetProperty("images").EnumerateArray());
                }
            }

            JsonElement[] images = all.ToArray();
            images.Should().HaveCount(views.Length * themes.Length * languages.Length * scales.Length);
            foreach (string theme in themes)
            {
                foreach (string language in languages)
                {
                    foreach (string view in views)
                    {
                        foreach (int scale in scales)
                        {
                            images.Should().Contain(
                                i => i.GetProperty("view").GetString() == view
                                    && i.GetProperty("theme").GetString() == theme
                                    && i.GetProperty("language").GetString() == language
                                    && i.GetProperty("scale").GetInt32() == scale,
                                "view {0} must be produced in {1}, {2}, at {3} %",
                                view,
                                theme,
                                language,
                                scale);
                        }
                    }
                }
            }

            foreach (JsonElement image in images)
            {
                string path = image.GetProperty("path").GetString()!;
                File.Exists(path).Should().BeTrue("PNG should exist at {0}", path);
                byte[] bytes = File.ReadAllBytes(path);
                bytes.Length.Should().BeGreaterThan(1000);
                // PNG magic signature: 89 50 4E 47 0D 0A 1A 0A
                bytes.Take(4).Should().Equal(0x89, 0x50, 0x4E, 0x47);
                image.GetProperty("pixelWidth").GetInt32().Should().BeGreaterThan(0);
                image.GetProperty("pixelHeight").GetInt32().Should().BeGreaterThan(0);
            }
        }
        finally
        {
            if (cleanup && Directory.Exists(outputDir))
            {
                Directory.Delete(outputDir, recursive: true);
            }
        }
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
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
