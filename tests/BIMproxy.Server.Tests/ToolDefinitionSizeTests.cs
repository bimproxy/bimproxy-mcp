// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core;
using BIMproxy.Core.Privacy;
using BIMproxy.Server.Revit;
using BIMproxy.Server.Tools;
using BIMproxy.Transport.Discovery;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Size budgets of the tool definitions (ADR 0036): the overview <c>describe_capabilities</c> returns and the definition of
/// each tool (description plus compact input schema). A change that grows a tool past its
/// budget fails here; raising a baseline needs the maintainer's agreement.
/// </summary>
public sealed class ToolDefinitionSizeTests
{
    private const int OverviewBaseline = 15000; // tools added in 0.4
    private const double OverviewAllowance = 0.12;
    private const double ExistingToolAllowance = 0.10;
    private const int ExistingToolCeiling = 8500;
    private const int NewToolCeiling = 6000;

    // Arguments shared by every write tool: counted once, under their own limit, not in each tool's budget.
    private static readonly string[] SharedWriteArguments = ["onWarning", "acceptWarnings"];
    private const int SharedWriteArgumentsLimit = 400;

    // Size of each existing tool, measured at the start of 0.4.
    private static readonly Dictionary<string, int> Baselines = new(StringComparer.Ordinal)
    {
        ["analyze_mep_network"] = 1458,
        ["analyze_sheet_layout"] = 1131,
        ["analyze_structural_connections"] = 1448,
        ["apply_parameter_table"] = 2677,
        ["apply_view_filter"] = 2808,
        ["apply_view_template"] = 1291,
        ["assign_material"] = 2732,
        ["assign_worksets"] = 1501,
        ["audit_families"] = 1331,
        ["capture_elements"] = 1371,
        ["capture_sheet"] = 1084,
        ["capture_view"] = 995,
        ["check_naming"] = 2034,
        ["checkpoint"] = 2230,
        ["clean_annotations"] = 1681,
        ["compute_room_finishes"] = 1597,
        ["connect_mep"] = 1889,
        ["create_3d_view_with_section_box"] = 2918,
        ["create_beam"] = 3203, // braces added in 0.4
        ["create_ceiling"] = 2125,
        ["create_column"] = 2841, // slanted columns added in 0.4
        ["create_dimension"] = 4100, // angular, arc length and spot kinds added in 0.4
        ["create_direct_shape"] = 3078,
        ["create_floor"] = 2461, // slope arrow added in 0.4
        ["create_foundation"] = 2763,
        ["create_grid"] = 2886,
        ["create_level"] = 1337,
        ["create_line_based"] = 1686,
        ["create_mep_curve"] = 3010,
        ["create_rebar"] = 3903, // rebar shapes added in 0.4
        ["create_reference_plane"] = 1657,
        ["create_roof"] = 2395,
        ["create_room"] = 2239,
        ["create_room_separator"] = 1489,
        ["create_rooms_in_closed_areas"] = 1920,
        ["create_schedule"] = 3038,
        ["create_section"] = 3004,
        ["create_sheet"] = 1884,
        ["create_stairs"] = 3900, // U-shaped, spiral and sketched stairs added in 0.4
        ["create_text_note"] = 2590, // width, rotation and leaders added in 0.4
        ["create_view"] = 1946,
        ["create_view_filter"] = 2418,
        ["create_view_special"] = 2373,
        ["create_wall"] = 2704,
        ["delete_elements"] = 1109,
        ["delete_level"] = 1360,
        ["describe_capabilities"] = 808,
        ["describe_tool"] = 1207,
        ["draw_detail"] = 2807,
        ["duplicate_view"] = 1651,
        ["edit_schedule"] = 7200, // fonts, colours and unit formats added in 0.4
        ["execute_batch"] = 1983,
        ["execute_csharp"] = 2518,
        ["export"] = 6413 + 970, // IFC options and sat added in 0.4
        ["find_annotation_gaps"] = 1722,
        ["find_clashes"] = 2847,
        ["find_duplicates"] = 1593,
        ["find_elements_in_volume"] = 1892,
        ["find_mep_issues"] = 1432,
        ["find_schedule_elements"] = 1529,
        ["get_changes_since"] = 1093,
        ["get_connectors"] = 900,
        ["get_coordinates"] = 1033,
        ["get_document_info"] = 797,
        ["get_element"] = 901, // worksharing fields and linkInstanceId added in 0.4
        ["get_element_geometry"] = 2034,
        ["get_model_overview"] = 613,
        ["get_panel_schedule"] = 1214,
        ["get_parameters"] = 1236,
        ["get_project_rules"] = 891,
        ["get_relationships"] = 1252,
        ["get_room_boundaries"] = 1532,
        ["get_schedule_data"] = 972,
        ["get_schedule_definition"] = 1240,
        ["get_selection"] = 614,
        ["get_view_settings"] = 2136,
        ["list_areas"] = 1146,
        ["list_categories"] = 1293,
        ["list_documents"] = 700,
        ["list_export_settings"] = 754,
        ["list_families"] = 833,
        ["list_family_files"] = 1461,
        ["list_grids"] = 851,
        ["list_keynotes"] = 1014,
        ["list_levels"] = 552,
        ["list_line_styles"] = 1710, // object styles of a category added in 0.4
        ["list_links"] = 1200, // image and point cloud kinds added in 0.4
        ["list_materials"] = 2121,
        ["list_mep_systems"] = 1227,
        ["list_parameter_definitions"] = 1292,
        ["list_phases"] = 1100, // phase filters and design options added in 0.4
        ["list_rebar"] = 1001,
        ["list_recent_documents"] = 795,
        ["list_revisions"] = 876,
        ["list_revit_instances"] = 556,
        ["list_sheets"] = 1597,
        ["list_spaces"] = 961,
        ["list_structural_loads"] = 803,
        ["list_types"] = 1098,
        ["list_view_filters"] = 934,
        ["list_views"] = 1065,
        ["list_worksets"] = 971,
        ["load_family"] = 2420, // type catalogs and open family documents added in 0.4
        ["manage_areas"] = 3820, // computation settings added in 0.4
        ["manage_global_parameters"] = 3046,
        ["manage_groups"] = 3536, // place and assembly views added in 0.4
        ["manage_line_styles"] = 4910, // object style and subcategory operations added in 0.4
        ["manage_links"] = 4550, // IFC, 3D, image, PDF and point cloud files added in 0.4
        ["manage_materials"] = 7914,
        ["manage_project_parameters"] = 4188,
        ["manage_revisions"] = 4460, // numbering settings, sequences and visibility added in 0.4
        ["manage_selections"] = 1991,
        ["manage_shared_parameters"] = 3638,
        ["manage_sheets"] = 5330, // guide grid assignment added in 0.4
        ["manage_spaces"] = 2749,
        ["manage_types"] = 6200, // set_layers, deck profiles, set_sweeps and set_regions added in 0.4
        ["manage_view_sets"] = 1821,
        ["manage_view_templates"] = 2157,
        ["material_takeoff"] = 1825,
        ["measure"] = 2733,
        ["model_statistics"] = 1139,
        ["modify_elements"] = 7150, // radial, set_curve, wall_join, copy_to_view, copy_from_document (legends too), align to an element and align_face added in 0.4
        ["modify_level"] = 1648,
        ["modify_wall"] = 2660,
        ["open_document"] = 1834 + 280, // worksets added in 0.4
        ["override_graphics"] = 3074,
        ["place_hosted_instance"] = 2099,
        ["place_instance"] = 3300, // viewId and end (detail components, annotation symbols) added in 0.4
        ["place_mep_family"] = 2152,
        ["place_view_on_sheet"] = 1914,
        ["preview_change_impact"] = 1757,
        ["purge_unused"] = 1544,
        ["qa_check"] = 2510,
        ["query_elements"] = 2593, // workset and phase filters added in 0.4
        ["read_chain"] = 2510,
        ["rename_elements"] = 2520,
        ["rename_view"] = 1584,
        ["renumber"] = 2250,
        ["run_tool"] = 586,
        ["run_write_tool"] = 742,
        ["save_document"] = 2532 + 510, // enable_worksharing added in 0.4
        ["set_coordinates"] = 3530, // project location operations added in 0.4
        ["set_crop_region"] = 2810, // polygon crops and crops of sections added in 0.4
        ["set_dialog_answers"] = 1705,
        ["set_parameters"] = 1942,
        ["set_project_info"] = 2567,
        ["set_selection"] = 671,
        ["set_system_classification"] = 2429,
        ["set_view_properties"] = 5740, // link display, shadows and sun settings added in 0.4
        ["set_view_range"] = 1808,
        ["show_elements"] = 1332,
        ["structural_loads"] = 4817, // load combinations added in 0.4
        ["tag_elements"] = 3410, // orientation, leader end, offset and material tags added in 0.4
        ["undo_action"] = 1131,
    };

    [Fact]
    public async Task Capabilities_overview_stays_within_the_size_budget()
    {
        var catalog = new McpToolCatalog();
        string sessions = FakeRevitHost.NewSessionsDirectory();
        try
        {
            EgressFilter egress = EgressFilter.ForServer();
            using var gateway = new RevitGateway(new SessionStore(sessions), BimproxyLimits.Default, egress, NullLogger<RevitGateway>.Instance);
            var executor = new ServerToolExecutor(catalog, egress, gateway);
            catalog.TryGet(DescribeCapabilitiesTool.Name, out ToolDescriptor describe);
            using JsonDocument empty = JsonDocument.Parse("{}");

            ServerToolExecutionResult answer = await executor.ExecuteAsync(describe, empty.RootElement, "size", TestContext.Current.CancellationToken);

            int length = answer.Result.Content.Single().Text!.Length;
            int limit = (int)(OverviewBaseline * (1 + OverviewAllowance));
            length.Should().BeLessThanOrEqualTo(limit, "the overview of describe_capabilities was " + OverviewBaseline + " characters, with " + (int)(OverviewAllowance * 100) + " percent allowed");
        }
        finally
        {
            if (System.IO.Directory.Exists(sessions))
            {
                System.IO.Directory.Delete(sessions, recursive: true);
            }
        }
    }

    [Fact]
    public void Every_tool_definition_stays_within_its_size_budget()
    {
        var catalog = new McpToolCatalog();
        var failures = new List<string>();
        foreach (Tool tool in catalog.Tools)
        {
            catalog.TryGet(tool.Name, out ToolDescriptor descriptor);
            int size = descriptor.Description.Length + JsonSerializer.Serialize(tool.InputSchema).Length - SharedArgumentsSize(tool);
            int limit = Baselines.TryGetValue(tool.Name, out int baseline)
                ? Math.Min((int)(baseline * (1 + ExistingToolAllowance)), ExistingToolCeiling)
                : NewToolCeiling;
            if (size > limit)
            {
                failures.Add(tool.Name + ": " + size + " characters, limit " + limit);
            }
        }

        failures.Should().BeEmpty("a tool definition grew past its budget: " + string.Join("; ", failures));
    }

    [Fact]
    public void Shared_write_arguments_stay_within_their_size_budget()
    {
        var catalog = new McpToolCatalog();
        int size = catalog.Tools.Select(SharedArgumentsSize).Max();
        size.Should().BePositive("write tools carry the shared warning arguments");
        size.Should().BeLessThanOrEqualTo(SharedWriteArgumentsLimit);
    }

    private static int SharedArgumentsSize(Tool tool)
    {
        if (!tool.InputSchema.TryGetProperty("properties", out JsonElement properties))
        {
            return 0;
        }

        int size = 0;
        foreach (string name in SharedWriteArguments)
        {
            if (properties.TryGetProperty(name, out JsonElement property))
            {
                // Property name, quotes, colon and separating comma.
                size += name.Length + 4 + JsonSerializer.Serialize(property).Length;
            }
        }

        return size;
    }
}
