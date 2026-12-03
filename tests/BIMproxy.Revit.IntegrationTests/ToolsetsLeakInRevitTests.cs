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

    /// <summary>Toolsets whose tools are covered (every optional toolset).</summary>
    private static readonly string[] Toolsets =
    [
        "families", "parameters", "materials", "export", "annotation", "views", "sheets", "schedules", "architecture", "structure",
        "mep", "coordination", "analysis", "documents", "elements", "qa",
    ];

    /// <summary>
    /// Exemption table: tools never called by the leak test, with the reason. A tool that is neither called nor listed here
    /// fails the coverage guard.
    /// </summary>
    private static readonly Dictionary<string, string> Exemptions = new()
    {
        ["open_document"] = "needs a second model on disk; covered by DocumentsInRevitTests and DocumentsSessionInRevitTests",
        ["export"] = "writes files outside the model and has no dry run; covered by ExportsInRevitTests",
        ["show_elements"] = "changes the view and the selection (or only opens a view) in the Revit window and has no dry run; covered by ViewsSheets3InRevitTests and ViewStateAndNamingInRevitTests",
        ["qa_check"] = "read tool of the qa toolset, leak-checked with the canaries by SheetsAndQualityAcceptanceInRevitTests and QaInRevitTests",
        ["get_project_rules"] = "read tool of the qa toolset, leak-checked with the canaries by SheetsAndQualityAcceptanceInRevitTests",
        ["create_mep_curve"] = "the Building model has no MEP types; covered by MepInRevitTests and the MEP leak test",
        ["connect_mep"] = "the Building model has no MEP elements to connect; covered by MepInRevitTests",
        ["capture_sheet"] = "returns an image (no text to scan, no dry run); covered by VisionInRevitTests and the OCR canary checks of VisionAcceptanceInRevitTests",
        ["create_section"] = "returns an image and creates a temporary view, no dry run; covered by VisionAcceptanceInRevitTests (OCR canary check) and VisionInRevitTests",
        ["create_3d_view_with_section_box"] = "returns an image and creates a temporary view, no dry run; covered by VisionInRevitTests",
        ["place_mep_family"] = "the Building model has no MEP family types; covered by MepInRevitTests",
        ["set_system_classification"] = "the Building model has no MEP systems; covered by MepInRevitTests",
    };

    /// <summary>Tools whose call is expected to succeed (arguments proven by the acceptance tests or empty): a clean error here fails the test.</summary>
    private static readonly HashSet<string> Strict =
    [
        "list_view_filters", "analyze_sheet_layout", "get_schedule_data", "get_schedule_definition", "find_schedule_elements",
        "list_revisions", "list_keynotes", "get_room_boundaries", "compute_room_finishes", "list_areas", "list_rebar",
        "list_structural_loads", "analyze_structural_connections", "list_line_styles", "list_materials", "material_takeoff", "list_family_files",
        "list_export_settings", "list_parameter_definitions", "find_clashes", "find_elements_in_volume", "measure",
        "model_statistics", "audit_families", "list_spaces", "list_mep_systems", "find_mep_issues", "list_recent_documents",
        "get_coordinates", "list_grids", "list_phases", "list_sheets", "list_links", "list_revit_instances", "get_element_geometry", "create_sheet", "place_view_on_sheet", "create_schedule", "tag_elements", "create_text_note",
        "create_floor", "create_ceiling", "create_roof", "create_reference_plane", "create_room", "create_room_separator",
        "create_column", "create_beam", "create_stairs", "create_view_filter", "override_graphics", "set_crop_region",
        "get_view_settings", "check_naming",
    ];

    /// <summary>Error codes that are never an acceptable answer: they would hide a product bug instead of a refused argument.</summary>
    private static readonly string[] BrokenCodes = ["internal_error", "tool_not_found", "revit_unavailable", "unknown_alias", "circuit_open"];

    [Fact]
    public async Task Every_phase_5_tool_answers_without_canaries_and_is_covered_or_exempt()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        // Model facts, read before the canaries (names are French: only ids are used).
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");
        long l00 = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();
        long l01 = levelItems[1].GetProperty("element").GetProperty("id").GetInt64();
        long lRoof = levelItems[2].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement[] plans = (await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" }))
            .GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        long planL01 = PlanOf(plans, l01);
        long planRoof = PlanOf(plans, lRoof);
        List<long> walls = await IdsAsync(client, "OST_Walls");
        List<long> doors = await IdsAsync(client, "OST_Doors");
        List<long> rooms = await IdsAsync(client, "OST_Rooms");
        walls.Count.Should().BeGreaterThanOrEqualTo(2);
        rooms.Should().NotBeEmpty();
        string modelVersion = levels.GetProperty("modelVersion").GetString()!;
        long wall1 = walls[0];
        long wall2 = walls[1];
        long wallType = FirstId(await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 1 }));
        long sheet = FirstId(await CallJsonAsync(client, "list_sheets", new()));
        long? material = TryFirstId(await ReadJsonAsync(client, "list_materials", new() { ["limit"] = 1 }), "items");
        long? filter = TryFirstId(await ReadJsonAsync(client, "list_view_filters", new() { ["limit"] = 1 }), "items");
        long? areaScheme = TryFirstId(await ReadJsonAsync(client, "list_areas", new() { ["limit"] = 1 }), "schemes");
        double[][] square = [[30, 0], [36, 0], [36, 6], [30, 6]];

        // The tools of the covered toolsets, with their risk, as the server lists them.
        JsonElement capabilities = await CallJsonAsync(client, "describe_capabilities", new());
        Dictionary<string, string> expected = capabilities.GetProperty("data").GetProperty("toolsets").EnumerateArray()
            .Where(t => Toolsets.Contains(t.GetProperty("name").GetString()))
            .SelectMany(t => t.GetProperty("tools").EnumerateArray())
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("risk").GetString()!);
        expected.Should().NotBeEmpty();

        string folder = Path.Combine(Path.GetTempPath(), "bimproxy-leak-" + Guid.NewGuid().ToString("N")[..6]);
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

            var calls = new List<(string Tool, Dictionary<string, object?> Arguments)>
            {
                // elements
                ("modify_elements", new() { ["ids"] = new[] { wall1 }, ["operation"] = "pin" }),
                ("get_element_geometry", new() { ["ids"] = new[] { wall1 } }),
                ("rename_elements", new() { ["ids"] = new[] { wall1 }, ["prefix"] = "Leak " }),
                ("renumber", new() { ["ids"] = new[] { wall1, wall2 }, ["target"] = "mark", ["start"] = 1 }),
                ("manage_groups", new() { ["operation"] = "list" }),

                // views (create_view, duplicate_view, rename_view and apply_view_template are former core tools)
                ("create_view", new() { ["kind"] = "floorPlan", ["name"] = "Leak plan", ["levelId"] = l00 }),
                ("duplicate_view", new() { ["viewId"] = planL01, ["name"] = "Leak duplicate" }),
                ("rename_view", new() { ["viewId"] = planL01, ["name"] = "Leak renamed" }),
                ("apply_view_template", new() { ["viewId"] = planL01 }),
                ("set_view_properties", new() { ["viewIds"] = new[] { planL01 }, ["scale"] = 100 }),
                ("manage_view_templates", new() { ["operation"] = "create_from_view", ["viewId"] = planL01, ["name"] = "Leak template" }),
                ("create_view_special", new() { ["kind"] = "callout", ["parentViewId"] = planL01, ["min"] = new[] { 0.0, 0.0 }, ["max"] = new[] { 5.0, 5.0 }, ["name"] = "Leak callout" }),
                ("list_view_filters", new()),
                ("get_view_settings", new() { ["viewId"] = planL01 }),
                ("create_view_filter", new() { ["name"] = "Leak filter", ["categories"] = new[] { "OST_Walls" } }),
                ("apply_view_filter", new() { ["viewId"] = planL01, ["filterId"] = filter ?? wallType }),
                ("override_graphics", new() { ["viewId"] = planL01, ["elementIds"] = walls.Take(5).ToArray(), ["overrides"] = new Dictionary<string, object?> { ["halftone"] = true } }),
                ("set_view_range", new() { ["viewId"] = planL01, ["top"] = 2.5 }),
                ("set_crop_region", new() { ["viewId"] = planL01, ["elementIds"] = walls.Take(5).ToArray(), ["margin"] = 1.0 }),

                // sheets
                ("list_sheets", new() { ["includeTitleBlock"] = true }),
                ("create_sheet", new() { ["number"] = "A-950", ["name"] = "Leak sheet" }),
                ("place_view_on_sheet", new() { ["sheetId"] = sheet, ["viewId"] = planRoof }),
                ("manage_sheets", new() { ["operation"] = "duplicate", ["sheetId"] = sheet }),
                ("analyze_sheet_layout", new() { ["sheetIds"] = new[] { sheet } }),
                ("manage_view_sets", new() { ["operation"] = "create", ["name"] = "Leak set", ["viewIds"] = new[] { planL01 } }),

                // schedules
                ("create_schedule", new() { ["category"] = "Doors", ["name"] = "Leak doors 2", ["fields"] = new[] { "ALL_MODEL_MARK" } }),
                ("get_schedule_data", new() { ["scheduleId"] = scheduleId, ["limit"] = 20 }),
                ("get_schedule_definition", new() { ["scheduleId"] = scheduleId }),
                ("edit_schedule", new() { ["scheduleId"] = scheduleId, ["changes"] = new object[] { new Dictionary<string, object?> { ["action"] = "set_itemize", ["itemized"] = true } } }),
                ("find_schedule_elements", new() { ["scheduleId"] = scheduleId, ["limit"] = 20 }),

                // annotation
                ("tag_elements", new() { ["viewId"] = planL01, ["category"] = "Doors" }),
                ("create_text_note", new() { ["viewId"] = planL01, ["text"] = "Leak note", ["position"] = P(2, 2) }),
                ("create_dimension", new() { ["viewId"] = planL01, ["ids"] = new[] { wall1, wall2 }, ["through"] = P(5, 5) }),
                ("clean_annotations", new()),
                ("draw_detail", new() { ["viewId"] = planL01, ["kind"] = "line", ["points"] = new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 0.0 } } }),
                ("list_revisions", new()),
                ("manage_revisions", new() { ["operation"] = "create", ["description"] = "Leak revision" }),
                ("list_keynotes", new()),

                // architecture (grids, phases, levels and walls are former core tools)
                ("create_grid", new() { ["name"] = "Leak grid", ["start"] = new[] { 30.0, -3.0 }, ["end"] = new[] { 36.0, -3.0 } }),
                ("list_grids", new()),
                ("list_phases", new()),
                ("modify_level", new() { ["id"] = l01, ["name"] = "Leak level" }),
                ("delete_level", new() { ["id"] = lRoof }),
                ("modify_wall", new() { ["ids"] = new[] { wall1 }, ["height"] = 3.0 }),
                ("create_floor", new() { ["levelId"] = l00, ["outline"] = square }),
                ("create_ceiling", new() { ["levelId"] = l00, ["offset"] = 2.7, ["outline"] = square }),
                ("create_roof", new() { ["levelId"] = lRoof, ["outline"] = square }),
                ("create_reference_plane", new() { ["levelId"] = l00, ["start"] = P(30, -2), ["end"] = P(36, -2), ["name"] = "Leak plane" }),
                ("create_room", new() { ["levelId"] = l00, ["allClosedSpaces"] = true }),
                ("create_room_separator", new() { ["viewId"] = planL01, ["points"] = new[] { new[] { 30.0, 3.0 }, new[] { 36.0, 3.0 } } }),
                ("create_stairs", new() { ["baseLevelId"] = l00, ["topLevelId"] = l01, ["path"] = new[] { new[] { 30.0, 10.0 }, new[] { 40.0, 10.0 } } }),
                ("place_instance", new() { ["typeId"] = wallType, ["point"] = P(31, 1), ["levelId"] = l00 }),
                ("create_line_based", new() { ["typeId"] = wallType, ["points"] = new[] { new[] { 30.0, 0.0 }, new[] { 36.0, 0.0 } }, ["levelId"] = l00 }),
                ("create_direct_shape", new() { ["shape"] = "box", ["points"] = square, ["height"] = 1.0, ["levelId"] = l00 }),
                ("create_direct_shape", new() { ["shape"] = "mesh", ["vertices"] = new[] { new[] { 40.0, 0.0, 0.0 }, new[] { 41.0, 0.0, 0.0 }, new[] { 40.0, 1.0, 0.0 } }, ["triangles"] = new[] { new[] { 0, 1, 2 } } }),
                ("get_room_boundaries", new() { ["ids"] = new[] { rooms[0] } }),
                ("compute_room_finishes", new() { ["limit"] = 20 }),
                ("create_rooms_in_closed_areas", new() { ["levelId"] = l00 }),
                ("list_areas", new() { ["limit"] = 20 }),
                ("manage_areas", new() { ["operation"] = "create_area_plan", ["areaSchemeId"] = areaScheme ?? wallType, ["levelId"] = l00 }),

                // structure
                ("create_column", new() { ["baseLevelId"] = l00, ["topLevelId"] = l01, ["points"] = new[] { new[] { 30.0, 0.0 } } }),
                ("create_beam", new() { ["levelId"] = l01, ["start"] = P(30, 0), ["end"] = P(36, 0) }),
                ("create_foundation", new() { ["kind"] = "isolated", ["levelId"] = l00, ["points"] = new[] { new[] { 30.0, 0.0 } } }),
                ("create_rebar", new() { ["kind"] = "set", ["hostId"] = wall1 }),
                ("list_rebar", new() { ["limit"] = 20 }),
                ("list_structural_loads", new()),
                ("structural_loads", new() { ["operation"] = "create_load_case", ["name"] = "Leak case" }),
                ("analyze_structural_connections", new() { ["limit"] = 20 }),

                // materials
                ("list_materials", new() { ["limit"] = 20, ["includeAssets"] = true }),
                ("manage_materials", new() { ["operation"] = "create", ["name"] = "Leak material", ["color"] = "#A0402A" }),
                ("manage_materials", new() { ["operation"] = "set_appearance", ["materialId"] = material ?? -1, ["appearanceColor"] = "#336699", ["textureFolder"] = FolderAlias, ["texturePath"] = "missing-canary.png" }),
                ("assign_material", new() { ["ids"] = new[] { wallType }, ["materialId"] = material ?? -1, ["layerIndex"] = 0 }),
                ("material_takeoff", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 20 }),

                // line styles (the style name is a canary candidate: it must never come back unmasked)
                ("list_line_styles", new() { ["includePatterns"] = true, ["limit"] = 20 }),
                ("manage_line_styles", new() { ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "create_style", ["name"] = "Leak line style", ["color"] = "#FF0000", ["weight"] = 3 } } }),

                // relationships, change impact and duplicates (read-only; the preview is always rolled back)
                ("get_relationships", new() { ["ids"] = new[] { wall1 } }),
                ("preview_change_impact", new() { ["operation"] = "delete", ["ids"] = new[] { wall1 } }),
                ("find_duplicates", new() { ["categories"] = new[] { "OST_Walls" } }),

                // parameter table (an unknown uniqueId: the row error must not echo model text unmasked)
                ("apply_parameter_table", new() { ["dryRun"] = true, ["rows"] = new object[] { new Dictionary<string, object?> { ["uniqueId"] = "leak-missing-row", ["values"] = new Dictionary<string, object?> { ["Comments"] = "Leak table" } } } }),

                // naming (the canary level is among the names read; proposals must stay aliased)
                ("check_naming", new() { ["limit"] = 100 }),
                ("find_annotation_gaps", new() { ["viewId"] = planL01 }),

                // families
                ("list_family_files", new() { ["folder"] = FolderAlias }),
                ("load_family", new() { ["folder"] = FolderAlias, ["path"] = "missing.rfa" }),
                ("manage_types", new() { ["operation"] = "duplicate", ["typeId"] = wallType, ["newName"] = "Leak type" }),
                ("purge_unused", new() { ["ids"] = new[] { wallType } }),

                // export
                ("list_export_settings", new()),

                // parameters
                ("list_parameter_definitions", new() { ["limit"] = 20 }),
                ("manage_project_parameters", new() { ["operation"] = "create", ["name"] = "Leak param", ["dataType"] = "text", ["categories"] = new[] { "OST_Walls" }, ["folder"] = FolderAlias, ["path"] = "Shared.txt" }),
                ("manage_shared_parameters", new() { ["operation"] = "create", ["folder"] = FolderAlias, ["path"] = "Shared.txt", ["name"] = "Leak shared", ["dataType"] = "text" }),
                ("manage_global_parameters", new() { ["operation"] = "create", ["name"] = "Leak global", ["dataType"] = "length", ["value"] = 1.5 }),

                // analysis
                ("find_clashes", new() { ["a"] = new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" } }, ["b"] = new Dictionary<string, object?> { ["categories"] = new[] { "OST_Doors" } }, ["limit"] = 20 }),
                ("find_elements_in_volume", new() { ["min"] = new[] { -5.0, -5.0, -5.0 }, ["max"] = new[] { 60.0, 60.0, 60.0 }, ["limit"] = 20 }),
                ("measure", new() { ["kind"] = "area_volume", ["ids"] = new[] { wall1 } }),
                ("model_statistics", new()),
                ("audit_families", new() { ["top"] = 20 }),

                // mep (reads on the Building model; the MEP model has its own test)
                ("list_spaces", new() { ["limit"] = 20 }),
                ("manage_spaces", new() { ["operation"] = "create", ["levelId"] = l00, ["allClosedAreas"] = true }),
                ("list_mep_systems", new() { ["limit"] = 20 }),
                ("analyze_mep_network", new() { ["elementId"] = wall1 }),
                ("find_mep_issues", new() { ["limit"] = 20 }),
                ("get_connectors", new() { ["ids"] = new[] { wall1 } }),
                ("get_panel_schedule", new()),

                // documents
                ("list_revit_instances", new()),
                ("save_document", new() { ["mode"] = "save" }),
                ("checkpoint", new() { ["operation"] = "list", ["folder"] = FolderAlias }),
                ("list_recent_documents", new()),
                ("set_project_info", new() { ["name"] = "Leak project" }),
                ("manage_selections", new() { ["operation"] = "list" }),

                // coordination
                ("list_links", new()),
                ("list_worksets", new()),
                ("get_changes_since", new() { ["modelVersion"] = modelVersion }),
                ("manage_links", new() { ["operation"] = "remove", ["instanceId"] = wall1 }),
                ("get_coordinates", new()),
                ("set_coordinates", new() { ["operation"] = "move_base_point", ["eastWest"] = 0.0, ["northSouth"] = 0.0, ["elevation"] = 0.0 }),
                ("assign_worksets", new() { ["ids"] = new[] { wall1 }, ["worksetId"] = 1 }),
            };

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
                    if (Strict.Contains(tool) || code is null || BrokenCodes.Contains(code))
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

            // Coverage guard: tools called + exemptions == every tool of the covered toolsets.
            // A tool may be called by several scenarios; coverage counts it once.
            string[] covered = called.Distinct(StringComparer.Ordinal).ToArray();
            covered.Intersect(Exemptions.Keys).Should().BeEmpty("a tool is either called or exempt");
            covered.Concat(Exemptions.Keys).Order().ToArray().Should().Equal(expected.Keys.Order().ToArray(), "every tool of the covered toolsets needs leak coverage or an exemption with a reason");
            Exemptions.Values.Should().OnlyContain(reason => reason.Length > 10);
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

    private static Dictionary<string, object?> P(double x, double y) => new() { ["x"] = x, ["y"] = y };

    private static long PlanOf(JsonElement[] plans, long levelId) =>
        plans.First(v => v.GetProperty("level").GetProperty("id").GetInt64() == levelId).GetProperty("element").GetProperty("id").GetInt64();

    private static long FirstId(JsonElement response) =>
        response.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

    /// <summary>First element id of a list in <c>data</c> (items with an 'element' reference), or null when the list is empty.</summary>
    private static long? TryFirstId(JsonElement response, string list)
    {
        JsonElement items = response.GetProperty("data").GetProperty(list);
        if (items.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement first = items[0];
        return first.TryGetProperty("element", out JsonElement element) ? element.GetProperty("id").GetInt64() : null;
    }
}
