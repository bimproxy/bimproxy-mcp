// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Tools;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Canary values written into Project Information of the working copy never reach the AI; a level named after the
/// project shows the project alias. Uses the Debug-only <c>bimproxy/dev/setProjectInfo</c> and <c>mutateLevel</c> methods.
/// </summary>
public sealed class AnonymizationInRevitTests
{
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    private static readonly string[] Canaries = ["Canary Client SA", "Canary Tower", "1 rue du Canari 75001 Paris", "Jean Canari"];

    [Fact]
    public async Task Project_information_canaries_never_reach_the_ai_and_a_level_shows_the_project_alias()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        await using ProjectInfoScope projectInfo = await ProjectInfoScope.SetAsync(
            dev,
            "{\"clientName\":\"Canary Client SA\",\"projectName\":\"Canary Tower\",\"address\":\"1 rue du Canari 75001 Paris\",\"author\":\"Jean Canari\"}");
        JsonElement created = await dev.Connection.SendRequestAsync(
            MutateLevelMethod,
            Json("{\"action\":\"create\",\"name\":\"L01 Canary Tower\",\"elevationMetres\":31.5}"),
            TestContext.Current.CancellationToken);
        long levelId = created.GetProperty("id").GetInt64();

        try
        {
            string raw = await CallRawAsync(client, "list_levels", new Dictionary<string, object?> { ["limit"] = 500 });

            foreach (string canary in Canaries.Concat(["Canary", "Canari"]))
            {
                raw.Should().NotContainEquivalentOf(canary);
            }

            using JsonDocument parsed = JsonDocument.Parse(raw);
            parsed.RootElement.GetProperty("privacy").GetString().Should().Be("protected");
            string[] names = [.. parsed.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!)];
            names.Should().Contain(n => Regex.IsMatch(n, "^L01 PROJECT_[0-9]+$"));

            // The same alias on a second call.
            string again = await CallRawAsync(client, "list_levels", new Dictionary<string, object?> { ["limit"] = 500 });
            string alias = names.Single(n => n.StartsWith("L01 PROJECT_", StringComparison.Ordinal));
            again.Should().Contain(alias);

            // Every tool that needs no argument, plus get_element on the canary level: no canary anywhere.
            // The 26 listed tools, then every optional read tool (the catalog, through run_tool) that needs no argument.
            IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
            IEnumerable<string> noArgumentTools = tools
                .Where(tool => !(tool.ProtocolTool.InputSchema.TryGetProperty("required", out JsonElement required) && required.GetArrayLength() > 0))
                .Select(tool => tool.Name)
                .Where(name => name != "set_selection")
                .Concat(ToolCatalog.All
                    .Where(d => d.Toolset != Toolsets.Core && d.Risk == RiskLevel.Read && !HasRequiredArguments(d))
                    .Select(d => d.Name));
            foreach (string toolName in noArgumentTools)
            {
                CallToolResult result = await client.CallToolRoutedAsync(toolName, new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
                string text = result.Content.OfType<TextContentBlock>().Single().Text;
                foreach (string canary in Canaries.Concat(["Canary", "Canari"]))
                {
                    text.Should().NotContainEquivalentOf(canary, "tool {0} leaked", toolName);
                }
            }

            string element = await CallRawAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { levelId } });
            element.Should().NotContainEquivalentOf("Canary").And.Contain("PROJECT_");

            // The AI searches with the alias it received: BIMproxy compares with the real name, the answer keeps the alias.
            string projectAlias = alias.Substring("L01 ".Length);
            string found = await CallRawAsync(client, "query_elements", new Dictionary<string, object?>
            {
                ["classes"] = new[] { "Level" },
                ["parameterFilters"] = new[] { new Dictionary<string, object?> { ["parameter"] = "DATUM_TEXT", ["op"] = "contains", ["value"] = projectAlias } },
                ["fields"] = new[] { "name" },
            });
            found.Should().NotContainEquivalentOf("Canary").And.Contain(alias);
            using (JsonDocument foundJson = JsonDocument.Parse(found))
            {
                foundJson.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
                    .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
                    .Should().Equal(levelId);
            }

            // Optional review screens: History shows "What the AI sees" for this last call (alias next to the real value, locally).
            string? captureDirectory = Environment.GetEnvironmentVariable("BIMPROXY_CAPTURE_DIR");
            if (!string.IsNullOrWhiteSpace(captureDirectory))
            {
                foreach (string theme in new[] { "light", "dark" })
                {
                    await dev.Connection.SendRequestAsync(
                        IpcProtocol.DevMethodPrefix + "capturePanel",
                        Json("{\"theme\":\"" + theme + "\",\"view\":\"history\",\"outputDirectory\":\"" + JsonEncodedText.Encode(captureDirectory) + "\"}"),
                        TestContext.Current.CancellationToken);
                }
            }
        }
        finally
        {
            await dev.Connection.SendRequestAsync(
                MutateLevelMethod,
                Json("{\"action\":\"delete\",\"id\":" + levelId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}"),
                TestContext.Current.CancellationToken);
            await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_folder_alias_that_contains_a_project_value_is_sent_replaced_and_accepted_back_in_that_form()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        // A single-token project name, so that it can sit inside an alias (an alias has no spaces).
        await using ProjectInfoScope projectInfo = await ProjectInfoScope.SetAsync(
            dev,
            "{\"clientName\":\"Canary Client SA\",\"projectName\":\"CanaryTower\",\"address\":\"1 rue du Canari 75001 Paris\",\"author\":\"Jean Canari\"}");
        string folder = Path.Combine(Path.GetTempPath(), "bimproxy-p08-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(folder);
        string previous = await AcceptanceSupport.SetFoldersAsync(
            dev,
            "[{\"alias\":\"CanaryTower-docs\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":true}]");

        try
        {
            // 1. The alias as the AI receives it: the project value is replaced, and no canary is anywhere.
            string settings = await CallRawAsync(client, "list_export_settings", new Dictionary<string, object?>());
            settings.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");
            using JsonDocument settingsJson = JsonDocument.Parse(settings);
            string received = settingsJson.RootElement.GetProperty("data").GetProperty("folders").EnumerateArray()
                .Select(f => f.GetProperty("alias").GetString()!)
                .Single(a => a.EndsWith("-docs", StringComparison.Ordinal));
            received.Should().MatchRegex("^PROJECT_[0-9]+-docs$");

            // 2. The AI sends that form back: every tool that takes a folder alias finds the folder, and echoes it the same way.
            string checkpoints = await CallRawAsync(client, "checkpoint", new Dictionary<string, object?> { ["operation"] = "list", ["folder"] = received });
            checkpoints.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");
            using (JsonDocument checkpointsJson = JsonDocument.Parse(checkpoints))
            {
                checkpointsJson.RootElement.GetProperty("data").GetProperty("data").GetProperty("folder").GetString().Should().Be(received);
            }

            string families = await CallRawAsync(client, "list_family_files", new Dictionary<string, object?> { ["folder"] = received });
            families.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");

            // 3. The alias as typed by the user also still works.
            _ = await CallRawAsync(client, "list_family_files", new Dictionary<string, object?> { ["folder"] = "CanaryTower-docs" });

            // 4. An alias nobody issued is refused with the existing error, without a canary.
            CallToolResult refused = await client.CallToolRoutedAsync(
                "list_family_files",
                new Dictionary<string, object?> { ["folder"] = "PROJECT_9999-docs" },
                cancellationToken: TestContext.Current.CancellationToken);
            refused.IsError.Should().BeTrue();
            string refusedText = refused.Content.OfType<TextContentBlock>().Single().Text;
            refusedText.Should().Contain("folder_not_allowed").And.NotContainEquivalentOf("Canary");
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "files", Json("{\"folders\":" + previous + "}"), TestContext.Current.CancellationToken);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool HasRequiredArguments(ToolDescriptor descriptor) =>
        descriptor.RequestType.GetProperties().Any(p => p.IsDefined(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), inherit: true));

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<string> CallRawAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        return text;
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
