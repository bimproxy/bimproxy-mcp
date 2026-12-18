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
/// No tool of the optional toolsets leaks model text. Canary values (Project Information, a level, a
/// wall comment) are planted in the working copy, then every tool of those toolsets is called through <c>run_tool</c> or
/// <c>run_write_tool</c> (writes with <c>dryRun</c>) with the smallest arguments read from the (French) model, and the raw text
/// of every response (data, errors, warnings, hints) must hold no canary. A coverage guard compares the tools called plus the
/// exemptions with every tool of those toolsets in <c>describe_capabilities</c>.
/// </summary>
public sealed class ToolsetsLeakInRevitTests
{
    private const string FolderAlias = "leakcheck";

    [Fact]
    public async Task Every_optional_tool_answers_without_canaries_and_is_covered_or_exempt()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        LeakFacts facts = await LeakToolSupport.ReadFactsAsync(client);
        string modelVersion = facts.ModelVersion;
        long wall1 = facts.Wall1;

        // The tools of the covered toolsets, with their risk, as the server lists them.
        JsonElement capabilities = await CallJsonAsync(client, "describe_capabilities", new());
        Dictionary<string, string> expected = capabilities.GetProperty("data").GetProperty("toolsets").EnumerateArray()
            .Where(t => LeakToolSupport.Toolsets.Contains(t.GetProperty("name").GetString()))
            .SelectMany(t => t.GetProperty("tools").EnumerateArray())
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("risk").GetString()!);
        expected.Should().NotBeEmpty();

        string folder = Path.Combine(TestInstance.OutputFolder, "bimproxy-leak-" + Guid.NewGuid().ToString("N")[..6]);
        _ = Directory.CreateDirectory(folder);
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"" + FolderAlias + "\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":true}]");
        await SaveAsync(dev);

        // The schedule to read: an existing one, else one created for real (undone at the end).
        var cleanup = new List<string>();
        long scheduleId;
        try
        {
            await using CanaryScope canaries = new(client, dev);
            await canaries.SetupAsync(wall1);

            JsonElement[] schedules = (await CallJsonAsync(client, "list_views", new() { ["viewType"] = "Schedule" }))
                .GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            if (schedules.Length > 0)
            {
                scheduleId = schedules[0].GetProperty("element").GetProperty("id").GetInt64();
            }
            else
            {
                JsonElement created = await WriteJsonAsync(client, "create_schedule", new() { ["category"] = "Doors", ["name"] = "Leak doors", ["fields"] = new[] { "ALL_MODEL_MARK" } });
                cleanup.Add(UndoId(created));
                scheduleId = created.GetProperty("data").GetProperty("data").GetProperty("schedule").GetProperty("id").GetInt64();
            }

            var calls = LeakToolSupport.BuildCalls(facts, scheduleId, FolderAlias);

            var called = new List<string>();
            var outcomes = new List<string>();
            var failures = new List<string>();
            foreach ((string tool, Dictionary<string, object?> arguments) in calls)
            {
                expected.Should().ContainKey(tool, "the leak test only calls tools of the covered toolsets");
                bool isRead = expected[tool] == "read";
                if (!isRead)
                {
                    arguments["dryRun"] = true;
                    arguments["idempotencyKey"] = Key("leak-" + tool);
                }

                CallToolResult result = await client.CallToolRoutedAsync(isRead ? "run_tool" : "run_write_tool", Gateway(tool, arguments), cancellationToken: Ct);
                string text = Text(result);
                AssertNoCanary(text, tool);
                called.Add(tool);

                if (result.IsError == true)
                {
                    string? code = ErrorCode(text);
                    outcomes.Add(tool + ": error " + code);
                    if (LeakToolSupport.Strict.Contains(tool) || code is null || LeakToolSupport.BrokenCodes.Contains(code))
                    {
                        failures.Add(tool + ": " + text);
                    }
                }
                else
                {
                    outcomes.Add(tool + ": ok");
                }
            }

            TestContext.Current.SendDiagnosticMessage("leak outcomes: " + string.Join("; ", outcomes));
            failures.Should().BeEmpty("a tool answered with an unexpected error (see the outcomes above)");

            LeakToolSupport.AssertCoverage(called, expected.Keys);
        }
        finally
        {
            for (int i = cleanup.Count - 1; i >= 0; i--)
            {
                CallToolResult undo = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = cleanup[i], ["idempotencyKey"] = Key("cleanup-" + i) },
                    cancellationToken: Ct);
                undo.IsError.Should().NotBe(true, "undoing the schedule: " + Text(undo));
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            Directory.Delete(folder, recursive: true);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task The_mep_reads_answer_without_canaries_on_the_mep_model()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        List<long> ducts = await IdsAsync(client, "OST_DuctCurves", 5);
        List<long> pipes = await IdsAsync(client, "OST_PipeCurves", 5);
        List<long> terminals = await IdsAsync(client, "OST_DuctTerminal", 5);
        List<long> fixtures = await IdsAsync(client, "OST_PlumbingFixtures", 5);
        Assert.SkipUnless(ducts.Count + pipes.Count + terminals.Count + fixtures.Count > 0, "Requires BIMproxy-Test-MEP.rvt (the active model has no MEP element).");
        long mepElement = ducts.Concat(pipes).Concat(terminals).Concat(fixtures).First();
        await SaveAsync(dev);

        await using CanaryScope canaries = new(client, dev);
        await canaries.SetupAsync(null);

        _ = await ReadJsonAsync(client, "list_mep_systems", new() { ["limit"] = 500 });
        _ = await ReadJsonAsync(client, "analyze_mep_network", new() { ["elementId"] = mepElement });
        _ = await ReadJsonAsync(client, "find_mep_issues", new() { ["limit"] = 500 });
        _ = await ReadJsonAsync(client, "get_connectors", new() { ["ids"] = new[] { mepElement } });
        _ = await ReadJsonAsync(client, "list_spaces", new() { ["limit"] = 500 });

        // The panel schedule is read, or refused clearly when the model has no electrical panel; either way no canary.
        CallToolResult panel = await client.CallToolRoutedAsync("run_tool", Gateway("get_panel_schedule", new()), cancellationToken: Ct);
        AssertNoCanary(Text(panel), "get_panel_schedule");
        if (panel.IsError == true)
        {
            Text(panel).Should().Contain("panel schedule");
        }
    }

}
