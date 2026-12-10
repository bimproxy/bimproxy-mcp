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
/// Revit 2027 integration tests for project rules: <c>bimproxy.rules.json</c> next to the working copy of
/// <c>BIMproxy-Test-Building.rvt</c>, summary in <c>get_model_overview</c>, <c>get_project_rules</c>, <c>qa_check</c>
/// naming and required parameters, invalid file reported, guidance never leaks.
/// </summary>
public sealed class RulesInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string RulesJson = "{ \"version\": 1, \"naming\": [ { \"kind\": \"views\", \"viewType\": \"FloorPlan\", \"pattern\": \"^Niveau .+$\", \"example\": \"Niveau L01\" }, { \"kind\": \"sheets\", \"target\": \"number\", \"pattern\": \"^A-\\\\d{3}$\" } ], \"requiredParameters\": [ { \"category\": \"OST_Doors\", \"parameters\": [\"ALL_MODEL_MARK\"] } ], \"guidance\": \"Canary Tower: names in French.\" }";

    [Fact]
    public async Task Building_model_reads_rules_checks_naming_and_never_leaks_the_guidance()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();
        string rulesPath = Path.Combine(RepositoryRoot(), "tests", "models", ".work", "bimproxy.rules.json");
        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        File.Delete(rulesPath);
        await SaveWorkingCopyAsync(devSession);
        string? undoCallId = null;

        try
        {
            // 1. No file: nothing in the overview, rules checks refused.
            JsonElement overview = await CallSuccessAsync(client, "get_model_overview", new Dictionary<string, object?>());
            overview.GetProperty("data").GetProperty("rules").GetProperty("present").GetBoolean().Should().BeFalse();
            CallToolResult noRules = await client.CallToolRoutedAsync("run_tool", Gateway("qa_check", new() { ["check"] = "naming" }), cancellationToken: TestContext.Current.CancellationToken);
            noRules.IsError.Should().BeTrue();

            // 2. Valid file: summary in the overview, guidance aliased.
            File.WriteAllText(rulesPath, RulesJson);
            overview = await CallSuccessAsync(client, "get_model_overview", new Dictionary<string, object?>());
            AssertNoCanaryLeak(overview.GetRawText());
            JsonElement rules = overview.GetProperty("data").GetProperty("rules");
            rules.GetProperty("valid").GetBoolean().Should().BeTrue(overview.GetRawText());
            rules.GetProperty("namingRules").GetInt32().Should().Be(2);
            rules.GetProperty("requiredParameterRules").GetInt32().Should().Be(1);
            rules.GetProperty("guidance").GetString().Should().Contain("names in French");

            JsonElement full = await CallSuccessAsync(client, "run_tool", Gateway("get_project_rules", new()));
            AssertNoCanaryLeak(full.GetRawText());
            full.GetProperty("data").GetProperty("naming")[0].GetProperty("pattern").GetString().Should().Be("^Niveau .+$");

            // 3. Naming: the 3 floor plans "B ..." do not follow the rule; sheet A-101 does.
            JsonElement naming = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "naming" }));
            JsonElement[] issues = naming.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            issues.Should().HaveCount(3, naming.GetRawText());
            issues.Should().OnlyContain(i => i.GetProperty("fixTool").GetString() == "rename_elements");
            long[] planIds = issues.Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();

            JsonElement renamed = await CallSuccessAsync(client, "rename_elements", new Dictionary<string, object?>
            {
                ["ids"] = planIds,
                ["find"] = "B ",
                ["replace"] = "Niveau ",
                ["idempotencyKey"] = NewKey("rename"),
            });
            undoCallId = renamed.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString();
            (await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "naming" })))
                .GetProperty("data").GetProperty("count").GetInt32().Should().Be(0);

            // 4. Required parameters: every door has a mark; the summary includes the rules checks.
            (await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "required_parameters" })))
                .GetProperty("data").GetProperty("count").GetInt32().Should().Be(0);
            JsonElement summary = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "summary" }));
            summary.GetProperty("data").GetProperty("counts").EnumerateArray().Select(c => c.GetProperty("check").GetString()).Should().Contain(["naming", "required_parameters"]);

            // 5. Invalid file: reported, rules ignored.
            File.WriteAllText(rulesPath, "{ \"version\": 3 }");
            overview = await CallSuccessAsync(client, "get_model_overview", new Dictionary<string, object?>());
            overview.GetProperty("data").GetProperty("rules").GetProperty("valid").GetBoolean().Should().BeFalse();
            overview.GetProperty("data").GetProperty("rules").GetProperty("errors")[0].GetString().Should().Contain("$.version");
        }
        finally
        {
            File.Delete(rulesPath);
            if (undoCallId is not null)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoCallId, ["idempotencyKey"] = NewKey("undo") },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

    private static void AssertNoCanaryLeak(string rawJson) =>
        rawJson.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = GetText(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, ParseJson("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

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

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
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
