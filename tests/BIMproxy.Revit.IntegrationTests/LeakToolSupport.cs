// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>Model facts read once from <c>BIMproxy-Test-Building.rvt</c>: the ids the leak tests need to build valid arguments.</summary>
internal sealed record LeakFacts(
    long L00,
    long L01,
    long LRoof,
    long PlanL01,
    long PlanRoof,
    List<long> Walls,
    List<long> Doors,
    List<long> Rooms,
    string ModelVersion,
    long Wall1,
    long Wall2,
    long WallType,
    long Sheet,
    long? Material,
    long? Filter,
    long? AreaScheme,
    long SketchOwner)
{
    /// <summary>Gets a square outline of 6 m, away from the model.</summary>
    public double[][] Square { get; } = [[30, 0], [36, 0], [36, 6], [30, 6]];
}

/// <summary>
/// What the toolset leak test and the leak inventory share: the exemption table, the smallest valid arguments of
/// every optional tool, the facts they need, and the coverage guard.
/// </summary>
internal static class LeakToolSupport
{    /// <summary>Toolsets whose tools are covered (every optional toolset).</summary>
    internal static readonly string[] Toolsets =
    [
        "families", "parameters", "materials", "export", "annotation", "views", "sheets", "schedules", "architecture", "structure",
        "mep", "coordination", "analysis", "documents", "elements", "qa",
    ];

    /// <summary>
    /// Exemption table: tools never called by the leak test, with the reason. A tool that is neither called nor listed here
    /// fails the coverage guard.
    /// </summary>
    internal static readonly Dictionary<string, string> Exemptions = new()
    {
        ["open_document"] = "needs a second model on disk; covered by DocumentsInRevitTests and DocumentsSessionInRevitTests",
        ["new_document"] = "creates a model on disk and makes it active; covered by DocumentsSessionInRevitTests",
        ["close_document"] = "closes a second open model; covered by DocumentsSessionInRevitTests",
        ["export"] = "writes files outside the model and has no dry run; covered by ExportsInRevitTests",
        ["show_elements"] = "changes the view and the selection (or only opens a view) in the Revit window and has no dry run; covered by ViewsSheets3InRevitTests and ViewStateAndNamingInRevitTests",
        ["qa_check"] = "read tool of the qa toolset, leak-checked with the canaries by SheetsAndQualityAcceptanceInRevitTests and QaInRevitTests",
        ["get_project_rules"] = "read tool of the qa toolset, leak-checked with the canaries by SheetsAndQualityAcceptanceInRevitTests",
        ["create_hosted_sweep"] = "the Building model has no gutter, fascia, slab edge or sweep type; covered by HostedSweepsInRevitTests (type name masked) and the canary leak test of the unit suite",
        ["create_mep_curve"] = "the Building model has no MEP types; covered by MepInRevitTests and the MEP leak test",
        ["connect_mep"] = "the Building model has no MEP elements to connect; covered by MepInRevitTests",
        ["capture_sheet"] = "returns an image (no text to scan, no dry run); covered by VisionInRevitTests and the OCR canary checks of VisionAcceptanceInRevitTests",
        ["create_section"] = "returns an image and creates a temporary view, no dry run; covered by VisionAcceptanceInRevitTests (OCR canary check) and VisionInRevitTests",
        ["create_3d_view_with_section_box"] = "returns an image and creates a temporary view, no dry run; covered by VisionInRevitTests",
        ["place_mep_family"] = "the Building model has no MEP family types; covered by MepInRevitTests",
        ["set_system_classification"] = "the Building model has no MEP systems; covered by MepInRevitTests",
        ["central_model"] = "needs a workshared model; covered by CentralModelInRevitTests",
        ["modify_mep"] = "the Building model has no ducts, pipes or spaces; covered by MepEditingInRevitTests",
        ["manage_electrical"] = "the Building model has no electrical equipment; covered by MepEditingInRevitTests",
        ["report_task"] = "leaves a report in the Revit panel and has no dry run; its response holds no text, checked by ReportTaskInRevitTests",
    };

    /// <summary>Tools whose call is expected to succeed (arguments proven by the acceptance tests or empty): a clean error here fails the test.</summary>
    internal static readonly HashSet<string> Strict =
    [
        "list_view_filters", "analyze_sheet_layout", "get_schedule_data", "get_schedule_definition", "find_schedule_elements",
        "list_revisions", "list_keynotes", "get_room_boundaries", "compute_room_finishes", "list_areas", "list_color_fill_schemes", "list_rebar",
        "list_structural_loads", "analyze_structural_connections", "list_line_styles", "list_fill_patterns", "list_materials", "material_takeoff", "list_family_files",
        "list_export_settings", "list_parameter_definitions", "find_clashes", "find_elements_in_volume", "measure",
        "model_statistics", "audit_families", "list_spaces", "list_mep_systems", "find_mep_issues", "list_recent_documents",
        "get_coordinates", "list_grids", "list_phases", "list_sheets", "list_links", "list_revit_instances", "get_element_geometry", "get_sketch", "get_curtain_grid", "create_sheet", "place_view_on_sheet", "create_schedule", "tag_elements", "create_text_note",
        "create_floor", "create_ceiling", "create_roof", "create_reference_plane", "create_room", "create_room_separator",
        "create_column", "create_beam", "create_stairs", "create_view_filter", "override_graphics", "set_crop_region",
        "get_view_settings", "check_naming",
    ];

    /// <summary>Error codes that are never an acceptable answer: they would hide a product bug instead of a refused argument.</summary>
    internal static readonly string[] BrokenCodes = ["internal_error", "tool_not_found", "revit_unavailable", "unknown_alias", "circuit_open"];

    /// <summary>Reads the ids the argument builders need; skips the test unless the active model is the Building test model.</summary>
    /// <param name="client">The MCP client.</param>
    /// <returns>The facts.</returns>
    public static async Task<LeakFacts> ReadFactsAsync(McpClient client)
    {        // Model facts, read before the canaries (names are French: only ids are used).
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
        long wallType = FirstId(await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 1 }));
        long sheet = FirstId(await CallJsonAsync(client, "list_sheets", new()));
        long? material = TryFirstId(await ReadJsonAsync(client, "list_materials", new() { ["limit"] = 1 }), "items");
        long? filter = TryFirstId(await ReadJsonAsync(client, "list_view_filters", new() { ["limit"] = 1 }), "items");
        long? areaScheme = TryFirstId(await ReadJsonAsync(client, "list_areas", new() { ["limit"] = 1 }), "schemes");
        double[][] square = [[30, 0], [36, 0], [36, 6], [30, 6]];
        string modelVersion = levels.GetProperty("modelVersion").GetString()!;
        long wall1 = walls[0];
        long wall2 = walls[1];

        // A floor to redraw; without one the call is refused cleanly (the sketch of a wall is not an outline).
        long sketchOwner = (await IdsAsync(client, "OST_Floors")).FirstOrDefault(wall1);

        return new LeakFacts(l00, l01, lRoof, planL01, planRoof, walls, doors, rooms, modelVersion, wall1, wall2, wallType, sheet, material, filter, areaScheme, sketchOwner);
    }

    /// <summary>The smallest valid call of every optional tool (the order and the arguments of the toolset leak test).</summary>
    /// <param name="facts">Facts of the model.</param>
    /// <param name="scheduleId">A schedule to read.</param>
    /// <param name="folderAlias">Alias of the allowed folder of the test.</param>
    /// <returns>The calls, in order.</returns>
    public static List<(string Tool, Dictionary<string, object?> Arguments)> BuildCalls(LeakFacts facts, long scheduleId, string folderAlias)
    {
        long l00 = facts.L00;
        long l01 = facts.L01;
        long lRoof = facts.LRoof;
        long planL01 = facts.PlanL01;
        long planRoof = facts.PlanRoof;
        List<long> walls = facts.Walls;
        List<long> rooms = facts.Rooms;
        string modelVersion = facts.ModelVersion;
        long wall1 = facts.Wall1;
        long wall2 = facts.Wall2;
        long wallType = facts.WallType;
        long sheet = facts.Sheet;
        long? material = facts.Material;
        long? filter = facts.Filter;
        long? areaScheme = facts.AreaScheme;
        double[][] square = facts.Square;

        var calls = new List<(string Tool, Dictionary<string, object?> Arguments)>
        {
            // elements
            ("modify_elements", new() { ["ids"] = new[] { wall1 }, ["operation"] = "pin" }),
            ("get_element_geometry", new() { ["ids"] = new[] { wall1 } }),
            ("get_sketch", new() { ["ids"] = new[] { wall1 } }),
            ("get_curtain_grid", new() { ["ids"] = new[] { wall1 } }),
            ("manage_curtain_wall", new() { ["id"] = wall1, ["dryRun"] = true, ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "add_grid_lines", ["direction"] = "vertical", ["positions"] = new[] { 1.0 } } } }),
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
            ("place_legend_component", new() { ["viewId"] = planL01, ["typeId"] = wallType, ["point"] = P(0, 0) }),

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
            ("list_phases", new() { ["includePhaseFilters"] = true, ["includeDesignOptions"] = true }),
            ("manage_phase_filters", new() { ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "create", ["name"] = "Leak phase filter" } } }),
            ("modify_level", new() { ["id"] = l01, ["name"] = "Leak level" }),
            ("delete_level", new() { ["id"] = lRoof }),
            ("modify_wall", new() { ["ids"] = new[] { wall1 }, ["height"] = 3.0 }),
            ("create_floor", new() { ["levelId"] = l00, ["outline"] = square }),
            ("create_ceiling", new() { ["levelId"] = l00, ["offset"] = 2.7, ["outline"] = square }),
            ("create_roof", new() { ["levelId"] = lRoof, ["outline"] = square }),
            ("create_reference_plane", new() { ["levelId"] = l00, ["start"] = P(30, -2), ["end"] = P(36, -2), ["name"] = "Leak plane" }),
            ("create_opening", new() { ["kind"] = "shaft", ["bottomLevelId"] = l00, ["topLevelId"] = l01, ["profile"] = square }),
            ("create_railing", new() { ["levelId"] = l00, ["path"] = new[] { new[] { 30.0, -6.0 }, new[] { 36.0, -6.0 } }, ["dryRun"] = true }),
            ("edit_slab_shape", new() { ["id"] = facts.SketchOwner, ["operation"] = "list" }),
            ("manage_parts", new() { ["operation"] = "list" }),
            ("create_from_mass", new() { ["operation"] = "faces", ["massId"] = wall1 }),
            ("modify_grid", new() { ["id"] = wall1, ["name"] = "Leak grid 2", ["dryRun"] = true }),
            ("manage_toposolid", new() { ["operation"] = "create", ["levelId"] = l00, ["outline"] = square, ["points"] = square.Select(p => new[] { p[0], p[1], 1.0 }).ToArray() }),
            ("edit_sketch", new() { ["id"] = facts.SketchOwner, ["outline"] = square, ["dryRun"] = true }),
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
            ("list_color_fill_schemes", new() { ["limit"] = 20 }),
            ("manage_color_fill", new() { ["operation"] = "apply", ["schemeId"] = wallType, ["viewId"] = planL01 }),

            // structure
            ("create_column", new() { ["baseLevelId"] = l00, ["topLevelId"] = l01, ["points"] = new[] { new[] { 30.0, 0.0 } } }),
            ("create_beam", new() { ["levelId"] = l01, ["start"] = P(30, 0), ["end"] = P(36, 0) }),
            ("create_foundation", new() { ["kind"] = "isolated", ["levelId"] = l00, ["points"] = new[] { new[] { 30.0, 0.0 } } }),
            ("create_rebar", new() { ["kind"] = "set", ["hostId"] = wall1 }),
            ("list_rebar", new() { ["limit"] = 20 }),
            ("list_structural_loads", new()),
            ("structural_loads", new() { ["operation"] = "create_load_case", ["name"] = "Leak case" }),
            ("create_reinforcement", new() { ["kind"] = "path", ["hostId"] = wall1, ["points"] = new[] { new[] { 30.0, 0.0, 1.0 }, new[] { 34.0, 0.0, 1.0 } } }),
            ("create_framing_system", new() { ["kind"] = "beam_system", ["levelId"] = l01, ["points"] = new[] { new[] { 30.0, 0.0 }, new[] { 36.0, 0.0 }, new[] { 36.0, 4.0 } }, ["spacing"] = 1.0 }),
            ("create_structural_joint", new() { ["kind"] = "connection", ["ids"] = new[] { wall1 } }),
            ("analyze_structural_connections", new() { ["limit"] = 20 }),

            // materials
            ("list_materials", new() { ["limit"] = 20, ["includeAssets"] = true, ["includeAppearanceProperties"] = true }),
            ("manage_materials", new() { ["operation"] = "create", ["name"] = "Leak material", ["color"] = "#A0402A" }),
            ("manage_materials", new() { ["operation"] = "set_appearance", ["materialId"] = material ?? -1, ["appearanceColor"] = "#336699", ["textureFolder"] = folderAlias, ["texturePath"] = "missing-canary.png" }),
            ("assign_material", new() { ["ids"] = new[] { wallType }, ["materialId"] = material ?? -1, ["layerIndex"] = 0 }),
            ("material_takeoff", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 20 }),

            // line styles (the style name is a canary candidate: it must never come back unmasked)
            ("list_line_styles", new() { ["includePatterns"] = true, ["limit"] = 20 }),
            ("manage_line_styles", new() { ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "create_style", ["name"] = "Leak line style", ["color"] = "#FF0000", ["weight"] = 3 } } }),
            ("list_line_styles", new() { ["category"] = "OST_Walls", ["limit"] = 20 }),
            ("manage_line_styles", new() { ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "create_subcategory", ["category"] = "OST_Walls", ["name"] = "Leak subcategory", ["weight"] = 2 } } }),
            ("list_fill_patterns", new() { ["includeGrids"] = true, ["includeUsage"] = true, ["limit"] = 20 }),
            ("manage_fill_patterns", new() { ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "create", ["name"] = "Leak pattern", ["target"] = "drafting", ["angle"] = 45.0, ["spacing"] = 0.003 } } }),
            ("reload_keynotes", new()),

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
            ("list_family_files", new() { ["folder"] = folderAlias }),
            ("load_family", new() { ["folder"] = folderAlias, ["path"] = "missing.rfa" }),
            ("edit_family", new() { ["operation"] = "list" }),
            ("manage_types", new() { ["operation"] = "duplicate", ["typeId"] = wallType, ["newName"] = "Leak type" }),
            ("purge_unused", new() { ["ids"] = new[] { wallType } }),

            // export
            ("list_export_settings", new()),
            ("manage_export_setups", new() { ["operation"] = "create", ["kind"] = "dwg", ["name"] = "Leak setup" }),

            // parameters
            ("list_parameter_definitions", new() { ["limit"] = 20 }),
            ("manage_project_parameters", new() { ["operation"] = "create", ["name"] = "Leak param", ["dataType"] = "text", ["categories"] = new[] { "OST_Walls" }, ["folder"] = folderAlias, ["path"] = "Shared.txt" }),
            ("manage_shared_parameters", new() { ["operation"] = "create", ["folder"] = folderAlias, ["path"] = "Shared.txt", ["name"] = "Leak shared", ["dataType"] = "text" }),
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
            ("checkpoint", new() { ["operation"] = "list", ["folder"] = folderAlias }),
            ("list_recent_documents", new()),
            ("manage_units", new() { ["operation"] = "list" }),
            ("manage_energy_settings", new() { ["operation"] = "list" }),
            ("manage_printing", new() { ["operation"] = "list" }),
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
            ("manage_worksets", new() { ["operation"] = "create", ["name"] = "Leak workset" }),
        };
        return calls;
    }

    /// <summary>Coverage guard: tools called plus exemptions equal every tool of the covered toolsets (a tool may be called by several scenarios).</summary>
    /// <param name="called">Names of the tools called.</param>
    /// <param name="expected">Names of every tool of the covered toolsets.</param>
    public static void AssertCoverage(IEnumerable<string> called, IEnumerable<string> expected)
    {
        string[] covered = called.Distinct(StringComparer.Ordinal).ToArray();
        covered.Intersect(Exemptions.Keys).Should().BeEmpty("a tool is either called or exempt");
        covered.Concat(Exemptions.Keys).Order().ToArray().Should().Equal(expected.Order().ToArray(), "every tool of the covered toolsets needs leak coverage or an exemption with a reason");
        Exemptions.Values.Should().OnlyContain(reason => reason.Length > 10);
    }
    internal static double[] P(double x, double y) => [x, y];

    internal static long PlanOf(JsonElement[] plans, long levelId) =>
        plans.First(v => v.GetProperty("level").GetProperty("id").GetInt64() == levelId).GetProperty("element").GetProperty("id").GetInt64();

    internal static long FirstId(JsonElement response) =>
        response.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

    /// <summary>First element id of a list in <c>data</c> (items with an 'element' reference), or null when the list is empty.</summary>
    internal static long? TryFirstId(JsonElement response, string list)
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
