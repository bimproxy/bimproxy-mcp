// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Sheets and quality acceptance on <c>BIMproxy-Test-Building.rvt</c>, through the MCP server
/// like a real AI client: one sheet per level with its floor plan, a door schedule on a new sheet, every door tagged,
/// a quality check whose duplicate door marks are fixed, then the plan views renamed after the project rules. Every
/// change is one journal entry undone in one call, no response holds a canary, and the model is back to its start.
/// </summary>
public sealed class SheetsAndQualityAcceptanceInRevitTests
{
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string SetProjectInfoMethod = IpcProtocol.DevMethodPrefix + "setProjectInfo";
    private const string RevealMethod = IpcProtocol.DevMethodPrefix + "reveal";
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string CanaryProject = "Canary Tower";
    private const string RulesJson = "{ \"version\": 1, \"naming\": [ { \"kind\": \"views\", \"viewType\": \"FloorPlan\", \"pattern\": \"^Niveau .+$\", \"example\": \"Niveau L01\" }, { \"kind\": \"sheets\", \"target\": \"number\", \"pattern\": \"^A-\\\\d{3}$\" } ], \"guidance\": \"Canary Tower: plan names in French.\" }";
    private static readonly string[] CanaryFragments = ["canar", "example.com", "bimproxy-test"];

    [Fact]
    public async Task Sheets_schedule_tags_quality_fix_and_rules_renaming_in_few_undoable_calls_without_leaks()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "The sheets and quality acceptance requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");

        string rulesPath = Path.Combine(RepositoryRoot(), "tests", "models", ".work", "bimproxy.rules.json");
        _ = await dev.Connection.SendRequestAsync(SetProjectInfoMethod, Json("{\"projectName\":\"" + CanaryProject + "\"}"), Ct);
        File.WriteAllText(rulesPath, RulesJson);
        await SaveAsync(dev);

        // Starting state.
        Dictionary<string, (long Id, long LevelId)> plans = (await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" }))
            .GetProperty("data").GetProperty("items").EnumerateArray()
            .ToDictionary(v => v.GetProperty("name").GetString()!, v => (v.GetProperty("element").GetProperty("id").GetInt64(), v.GetProperty("level").GetProperty("id").GetInt64()));
        int sheetsBefore = (await CallJsonAsync(client, "list_sheets", new() { ["limit"] = 500 })).GetProperty("data").GetProperty("totalCount").GetInt32();
        Dictionary<long, string> marksBefore = await DoorMarksAsync(client);
        int doorTagsBefore = await CountAsync(client, "OST_DoorTags");
        long[] doorIds = marksBefore.Keys.ToArray();
        var undoCallIds = new List<string>();

        try
        {
            // Defect to fix: two doors with the same mark (the generated model has none).
            JsonElement duplicate = await CallJsonAsync(client, "set_parameters", new()
            {
                ["changes"] = doorIds.Take(2).Select(id => new Dictionary<string, object?> { ["id"] = id, ["parameter"] = "ALL_MODEL_MARK", ["value"] = "DUP" }).ToArray(),
                ["idempotencyKey"] = Key("defect"),
            });
            string defectCallId = UndoId(duplicate);
            await SaveAsync(dev);

            // 1. The AI reads the rules from the overview.
            JsonElement overview = await CallJsonAsync(client, "get_model_overview", new());
            overview.GetProperty("data").GetProperty("rules").GetProperty("valid").GetBoolean().Should().BeTrue();

            // 2. One batch: a sheet per level not yet on a sheet (B L01 is already on A-101), a door schedule on its own sheet.
            string version = overview.GetProperty("modelVersion").GetString()!;
            JsonElement sheets = await CallJsonAsync(client, "execute_batch", new()
            {
                ["operations"] = new object[]
                {
                    Op("create_sheet", new() { ["number"] = "A-100", ["name"] = "Niveau L00" }),
                    Op("place_view_on_sheet", new() { ["sheetId"] = "$1.data.sheet.element.id", ["viewId"] = plans["B L00"].Id }),
                    Op("create_sheet", new() { ["number"] = "A-102", ["name"] = "Niveau Roof" }),
                    Op("place_view_on_sheet", new() { ["sheetId"] = "$3.data.sheet.element.id", ["viewId"] = plans["B Roof"].Id }),
                    Op("create_schedule", new()
                    {
                        ["category"] = "Doors",
                        ["name"] = "Door schedule",
                        ["fields"] = new[] { "ALL_MODEL_MARK", "ELEM_TYPE_PARAM" },
                        ["sort"] = new[] { new Dictionary<string, object?> { ["field"] = "ALL_MODEL_MARK" } },
                    }),
                    Op("create_sheet", new() { ["number"] = "A-900", ["name"] = "Door schedule" }),
                    Op("place_view_on_sheet", new() { ["sheetId"] = "$6.data.sheet.element.id", ["viewId"] = "$5.data.schedule.id" }),
                },
                ["modelVersion"] = version,
                ["idempotencyKey"] = Key("sheets"),
            });
            undoCallIds.Add(UndoId(sheets));
            (await CallJsonAsync(client, "list_sheets", new() { ["limit"] = 500 })).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(sheetsBefore + 3);

            // 3. One batch: every door tagged in the plans of the levels that have doors.
            JsonElement tags = await CallJsonAsync(client, "execute_batch", new()
            {
                ["operations"] = new object[]
                {
                    Op("tag_elements", new() { ["viewId"] = plans["B L00"].Id, ["category"] = "Doors" }),
                    Op("tag_elements", new() { ["viewId"] = plans["B L01"].Id, ["category"] = "Doors" }),
                },
                ["idempotencyKey"] = Key("tags"),
            });
            undoCallIds.Add(UndoId(tags));
            (await CountAsync(client, "OST_DoorTags")).Should().Be(doorTagsBefore + doorIds.Length, "every door is tagged once");

            // 4. Quality check: the duplicate marks, with renumber as the fix; fixed in one call.
            JsonElement qa = await CallJsonAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "duplicate_marks", ["category"] = "Doors" }));
            JsonElement[] issues = qa.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            issues.Should().HaveCount(2);
            issues.Should().OnlyContain(i => i.GetProperty("fixTool").GetString() == "renumber");
            JsonElement renumbered = await CallJsonAsync(client, "renumber", new()
            {
                ["ids"] = issues.Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray(),
                ["target"] = "mark",
                ["prefix"] = "D",
                ["digits"] = 2,
                ["idempotencyKey"] = Key("renumber"),
            });
            undoCallIds.Add(UndoId(renumbered));
            (await CallJsonAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "duplicate_marks", ["category"] = "Doors" })))
                .GetProperty("data").GetProperty("count").GetInt32().Should().Be(0);

            // 5. Rules: the plans do not follow the naming rule; renamed in one call; the check is then clean.
            JsonElement naming = await CallJsonAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "naming" }));
            long[] badPlans = naming.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            badPlans.Should().BeEquivalentTo(plans.Values.Select(p => p.Id), "only the 3 plans break a rule: the new sheet numbers follow A-000");
            JsonElement renamed = await CallJsonAsync(client, "rename_elements", new()
            {
                ["ids"] = badPlans,
                ["find"] = "B ",
                ["replace"] = "Niveau ",
                ["idempotencyKey"] = Key("rename"),
            });
            undoCallIds.Add(UndoId(renamed));
            (await CallJsonAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "naming" })))
                .GetProperty("data").GetProperty("count").GetInt32().Should().Be(0);

            // 6. Four write calls for the whole request, one journal entry each with the elements it touched.
            JsonElement journal = await dev.Connection.SendRequestAsync(RevealMethod, Json("{\"action\":\"recentJournal\"}"), Ct);
            JsonElement[] entries = journal.GetProperty("recentJournal").EnumerateArray()
                .Where(e => undoCallIds.Contains(e.GetProperty("callId").GetString()!)).ToArray();
            entries.Should().HaveCount(4);
            entries.Should().OnlyContain(e => e.GetProperty("affectedElementCount").GetInt32() > 0);
            entries.Should().OnlyContain(e => !e.GetProperty("argumentsJson").GetString()!.Contains("anary", StringComparison.OrdinalIgnoreCase));

            // 7. Undo, latest first: one call per request step, then the defect; the model is back to its start.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = undoCallIds[i], ["idempotencyKey"] = Key("undo-" + i) });
                undoCallIds.RemoveAt(i);
            }

            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = defectCallId, ["idempotencyKey"] = Key("undo-defect") });

            (await CallJsonAsync(client, "list_sheets", new() { ["limit"] = 500 })).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(sheetsBefore);
            (await CountAsync(client, "OST_DoorTags")).Should().Be(doorTagsBefore);
            (await DoorMarksAsync(client)).Should().BeEquivalentTo(marksBefore);
            (await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" })).GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(v => v.GetProperty("name").GetString()).Should().BeEquivalentTo(plans.Keys);
        }
        finally
        {
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["idempotencyKey"] = Key("cleanup-" + i) },
                    cancellationToken: Ct);
            }

            File.Delete(rulesPath);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Every_phase_4_write_tool_and_the_gateway_answer_without_canaries()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt.");

        string rulesPath = Path.Combine(RepositoryRoot(), "tests", "models", ".work", "bimproxy.rules.json");
        _ = await dev.Connection.SendRequestAsync(SetProjectInfoMethod, Json("{\"projectName\":\"" + CanaryProject + "\"}"), Ct);
        string projectAlias = await ProjectAlias.ResolveAsync(client);
        JsonElement created = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"create\",\"name\":\"Roof Canary Tower\",\"elevationMetres\":11.0}"), Ct);
        long canaryLevel = created.GetProperty("id").GetInt64();
        File.WriteAllText(rulesPath, RulesJson);
        await SaveAsync(dev);

        try
        {
            long l00 = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();
            long l01 = levelItems[1].GetProperty("element").GetProperty("id").GetInt64();
            JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
            long planL01 = views.GetProperty("data").GetProperty("items").EnumerateArray()
                .First(v => v.GetProperty("level").GetProperty("id").GetInt64() == l01).GetProperty("element").GetProperty("id").GetInt64();
            long planRoof = views.GetProperty("data").GetProperty("items").EnumerateArray()
                .First(v => v.GetProperty("name").GetString() == "B Roof").GetProperty("element").GetProperty("id").GetInt64();
            long[] doors = (await DoorMarksAsync(client)).Keys.ToArray();
            long[] walls = (await CallJsonAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["levelId"] = l01, ["fields"] = Array.Empty<string>() }))
                .GetProperty("data").GetProperty("items").EnumerateArray().Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            long sheet = (await CallJsonAsync(client, "list_sheets", new())).GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
            double[][] square = [[30, 0], [36, 0], [36, 6], [30, 6]];

            // Reads of the optional toolsets, through the read gateway.
            var reads = new List<(string Tool, Dictionary<string, object?> Arguments)>
            {
                ("qa_check", new() { ["check"] = "summary" }),
                ("qa_check", new() { ["check"] = "warnings" }),
                ("qa_check", new() { ["check"] = "naming" }),
                ("get_project_rules", new()),
                ("list_view_filters", new()),
            };
            foreach ((string tool, Dictionary<string, object?> arguments) in reads)
            {
                CallToolResult result = await client.CallToolRoutedAsync("run_tool", Gateway(tool, arguments), cancellationToken: Ct);
                result.IsError.Should().NotBe(true, tool + ": " + Text(result));
                AssertNoCanary(Text(result), tool);
            }

            // Dry runs of every write tool of this scenario, through the write gateway: same answer as a real write, model unchanged.
            var writes = new List<(string Tool, Dictionary<string, object?> Arguments)>
            {
                ("create_sheet", new() { ["number"] = "A-950", ["name"] = projectAlias + " sheet" }),
                ("place_view_on_sheet", new() { ["sheetId"] = sheet, ["viewId"] = planRoof }),
                ("create_schedule", new() { ["category"] = "Doors", ["name"] = projectAlias + " doors", ["fields"] = new[] { "ALL_MODEL_MARK" } }),
                ("tag_elements", new() { ["viewId"] = planL01, ["category"] = "Doors" }),
                ("create_text_note", new() { ["viewId"] = planL01, ["text"] = projectAlias + " note", ["position"] = P(2, 2) }),
                ("create_floor", new() { ["levelId"] = canaryLevel, ["outline"] = square }),
                ("create_ceiling", new() { ["levelId"] = l00, ["offset"] = 2.7, ["outline"] = square }),
                ("create_roof", new() { ["levelId"] = canaryLevel, ["outline"] = square }),
                ("create_reference_plane", new() { ["levelId"] = l00, ["start"] = P(30, -2), ["end"] = P(36, -2), ["name"] = projectAlias + " plane" }),
                ("create_room", new() { ["levelId"] = l00, ["allClosedSpaces"] = true }),
                ("create_room_separator", new() { ["viewId"] = planL01, ["points"] = new[] { new[] { 30.0, 3.0 }, new[] { 36.0, 3.0 } } }),
                ("create_column", new() { ["baseLevelId"] = l00, ["topLevelId"] = l01, ["points"] = new[] { new[] { 30.0, 0.0 } } }),
                ("create_beam", new() { ["levelId"] = l01, ["start"] = P(30, 0), ["end"] = P(36, 0) }),
                ("create_stairs", new() { ["baseLevelId"] = l00, ["topLevelId"] = l01, ["path"] = new[] { new[] { 30.0, 10.0 }, new[] { 40.0, 10.0 } } }),
                ("create_view_filter", new() { ["name"] = projectAlias + " filter", ["categories"] = new[] { "OST_Walls" } }),
                ("override_graphics", new() { ["viewId"] = planL01, ["elementIds"] = walls, ["overrides"] = new Dictionary<string, object?> { ["halftone"] = true } }),
                ("set_crop_region", new() { ["viewId"] = planL01, ["elementIds"] = walls, ["margin"] = 1.0 }),
            };
            foreach ((string tool, Dictionary<string, object?> arguments) in writes)
            {
                arguments["dryRun"] = true;
                arguments["idempotencyKey"] = Key("leak-" + tool);
                CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway(tool, arguments), cancellationToken: Ct);
                result.IsError.Should().NotBe(true, tool + ": " + Text(result));
                AssertNoCanary(Text(result), tool);
            }

            // Core mass operations, dry run.
            var core = new List<(string Tool, Dictionary<string, object?> Arguments)>
            {
                ("rename_elements", new() { ["ids"] = new[] { canaryLevel }, ["find"] = "Roof", ["replace"] = "Top" }),
                ("renumber", new() { ["ids"] = doors, ["target"] = "mark", ["prefix"] = projectAlias + "-" }),
            };
            foreach ((string tool, Dictionary<string, object?> arguments) in core)
            {
                arguments["dryRun"] = true;
                arguments["idempotencyKey"] = Key("leak-" + tool);
                CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
                result.IsError.Should().NotBe(true, tool + ": " + Text(result));
                AssertNoCanary(Text(result), tool);
            }

            (await IsModifiedAsync(dev)).Should().BeFalse("every dry run rolls back");
        }
        finally
        {
            File.Delete(rulesPath);
            _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"delete\",\"id\":" + canaryLevel + "}"), Ct);
            await SaveAsync(dev);
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Op(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static Dictionary<string, object?> P(double x, double y) => new() { ["x"] = x, ["y"] = y };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static void AssertNoCanary(string text, string? tool = null)
    {
        foreach (string fragment in CanaryFragments)
        {
            text.Should().NotContainEquivalentOf(fragment, "no AI response may contain a canary ({0})", tool ?? "response");
        }
    }

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        AssertNoCanary(text, tool);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallJsonAsync(client, "query_elements", new()
        {
            ["categories"] = new[] { category },
            ["fields"] = Array.Empty<string>(),
            ["limit"] = 500,
        });
        return result.GetProperty("data").GetProperty("items").GetArrayLength();
    }

    private static async Task<Dictionary<long, string>> DoorMarksAsync(McpClient client)
    {
        JsonElement result = await CallJsonAsync(client, "query_elements", new()
        {
            ["categories"] = new[] { "OST_Doors" },
            ["fields"] = new[] { "ALL_MODEL_MARK" },
            ["limit"] = 500,
        });
        return result.GetProperty("data").GetProperty("items").EnumerateArray().ToDictionary(
            d => d.GetProperty("element").GetProperty("id").GetInt64(),
            d => d.GetProperty("parameters")[0].GetProperty("value").GetString() ?? string.Empty);
    }

    private static async Task<bool> IsModifiedAsync(ClientSession dev)
    {
        JsonElement raw = await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
    }

    private static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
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
