// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Execution;

namespace BIMproxy.Core.Presentation;

/// <summary>Unified state set used across the compact panel, expanded window, and ribbon button (docs/contributing/ui-design.md §4).</summary>
public enum UiState
{
    /// <summary>No MCP client connected.</summary>
    Disconnected,

    /// <summary>Connected and idle.</summary>
    Ready,

    /// <summary>A request just arrived from the AI.</summary>
    RequestReceived,

    /// <summary>Waiting for Revit to become available.</summary>
    Queued,

    /// <summary>Reading the model.</summary>
    Reading,

    /// <summary>Modifying the model inside a transaction.</summary>
    Modifying,

    /// <summary>Regenerating the model.</summary>
    Regenerating,

    /// <summary>Capturing a view or image.</summary>
    Capturing,

    /// <summary>Waiting for user approval.</summary>
    ConfirmationNeeded,

    /// <summary>Completed successfully.</summary>
    Completed,

    /// <summary>Cancelled or declined.</summary>
    Cancelled,

    /// <summary>Failed with an error.</summary>
    Error,
}

/// <summary>Semantic colour role mapped to theme brush keys in <c>Tokens.{Light,Dark}.xaml</c>.</summary>
public enum UiTone
{
    /// <summary>Neutral muted tone (<c>Bn.Text3</c>).</summary>
    Neutral,

    /// <summary>Success / ready tone (<c>Bn.Ok</c>).</summary>
    Ok,

    /// <summary>Active working tone (<c>Bn.Accent</c>).</summary>
    Accent,

    /// <summary>Queued / attention needed tone (<c>Bn.Warn</c>).</summary>
    Warn,

    /// <summary>Error tone (<c>Bn.Err</c>).</summary>
    Err,
}

/// <summary>Visual state of the 12 px badge drawn on the Revit ribbon button (docs/contributing/ui-design.md §4).</summary>
public enum RibbonBadgeKind
{
    /// <summary>No badge (disconnected).</summary>
    None,

    /// <summary>Green ready badge (<c>Bn.Ok</c>).</summary>
    Ok,

    /// <summary>Blue working badge (<c>Bn.Accent</c>).</summary>
    Accent,

    /// <summary>Amber attention-needed badge (<c>Bn.Warn</c>).</summary>
    Warn,

    /// <summary>Red error badge (<c>Bn.Err</c>), shown after an error until opened.</summary>
    Err,
}

/// <summary>Presentation metadata for a single <see cref="UiState"/>.</summary>
public sealed record StatePresentation(
    UiState State,
    string LabelKey,
    string IconKey,
    UiTone Tone,
    bool IsWorking,
    bool IsAssertive);

/// <summary>
/// Pure mapping from <see cref="ActivityState"/>, <see cref="ConnectionState"/>, and <see cref="UiState"/> to
/// presentation keys.
/// </summary>
public static class StatePresentationMapper
{
    /// <summary>Resource key for the dialog-blocking action prompt.</summary>
    public const string CloseDialogActionKey = "NeedsYou_CloseDialog";

    /// <summary>Maps an <see cref="ActivityState"/> to a <see cref="UiState"/>.</summary>
    public static UiState FromActivityState(ActivityState state) => state switch
    {
        ActivityState.Received => UiState.RequestReceived,
        ActivityState.Queued => UiState.Queued,
        ActivityState.WaitingForRevit => UiState.Queued,
        ActivityState.Reading => UiState.Reading,
        ActivityState.Modifying => UiState.Modifying,
        ActivityState.Completed => UiState.Completed,
        ActivityState.Cancelled => UiState.Cancelled,
        ActivityState.Failed => UiState.Error,
        _ => UiState.Error,
    };

    /// <summary>Maps a <see cref="ConnectionState"/> to a <see cref="UiState"/>.</summary>
    public static UiState FromConnectionState(ConnectionState connection) => connection switch
    {
        ConnectionState.Ready => UiState.Ready,
        _ => UiState.Disconnected,
    };

    /// <summary>Returns the presentation metadata for a <see cref="UiState"/>.</summary>
    public static StatePresentation Describe(UiState state) => state switch
    {
        UiState.Disconnected => new StatePresentation(state, "State_Disconnected", "Icon.Unplugged", UiTone.Neutral, IsWorking: false, IsAssertive: false),
        UiState.Ready => new StatePresentation(state, "State_Ready", "Icon.Circle", UiTone.Ok, IsWorking: false, IsAssertive: false),
        UiState.RequestReceived => new StatePresentation(state, "State_RequestReceived", "Icon.ArrowIn", UiTone.Accent, IsWorking: true, IsAssertive: false),
        UiState.Queued => new StatePresentation(state, "State_Queued", "Icon.Clock", UiTone.Warn, IsWorking: true, IsAssertive: false),
        UiState.Reading => new StatePresentation(state, "State_Reading", "Icon.Lines", UiTone.Accent, IsWorking: true, IsAssertive: false),
        UiState.Modifying => new StatePresentation(state, "State_Modifying", "Icon.Pencil", UiTone.Accent, IsWorking: true, IsAssertive: false),
        UiState.Regenerating => new StatePresentation(state, "State_Regenerating", "Icon.CircularArrow", UiTone.Accent, IsWorking: true, IsAssertive: false),
        UiState.Capturing => new StatePresentation(state, "State_Capturing", "Icon.Camera", UiTone.Accent, IsWorking: true, IsAssertive: false),
        UiState.ConfirmationNeeded => new StatePresentation(state, "State_ConfirmationNeeded", "Icon.ExclamationCircle", UiTone.Warn, IsWorking: true, IsAssertive: true),
        UiState.Completed => new StatePresentation(state, "State_Completed", "Icon.Check", UiTone.Ok, IsWorking: false, IsAssertive: false),
        UiState.Cancelled => new StatePresentation(state, "State_Cancelled", "Icon.Cross", UiTone.Neutral, IsWorking: false, IsAssertive: false),
        UiState.Error => new StatePresentation(state, "State_Error", "Icon.WarningTriangle", UiTone.Err, IsWorking: false, IsAssertive: true),
        _ => new StatePresentation(UiState.Error, "State_Error", "Icon.WarningTriangle", UiTone.Err, IsWorking: false, IsAssertive: true),
    };

    /// <summary>Returns the presentation metadata for an <see cref="ActivityState"/>.</summary>
    public static StatePresentation Describe(ActivityState state) => Describe(FromActivityState(state));

    /// <summary>Returns whether a call in <see cref="ActivityState"/> is still running.</summary>
    public static bool IsInProgress(ActivityState state) => state is
        ActivityState.Received
        or ActivityState.Queued
        or ActivityState.WaitingForRevit
        or ActivityState.Reading
        or ActivityState.Modifying;

    /// <summary>Returns whether a waiting cause string represents a user-actionable blocker such as a Revit dialog.</summary>
    public static bool IsUserActionableCause(string? cause)
    {
        if (string.IsNullOrWhiteSpace(cause))
        {
            return false;
        }

        string trimmed = cause!.Trim();
        if (string.Equals(trimmed, RevitStatePolicy.DefaultBusyCause, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, RevitStatePolicy.SynchronizingCause, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns the resource key describing what the user should do for a waiting cause, or null when no user action
    /// is required.
    /// </summary>
    /// <param name="cause">Technical waiting cause</param>
    /// <returns>A resource key in <c>Strings.resx</c>, or null</returns>
    public static string? GetWaitingActionKey(string? cause) =>
        IsUserActionableCause(cause) ? CloseDialogActionKey : null;

    /// <summary>
    /// Determines the ribbon button badge kind from the current connection, active state, attention flag, and unread
    /// error flag.
    /// </summary>
    /// <param name="connection">Current MCP connection state</param>
    /// <param name="activeState">Active call state, or null when idle</param>
    /// <param name="needsUser">True when an approval or user-actionable Revit dialog is blocking execution</param>
    /// <param name="hasUnreadError">True when an error occurred since the user last opened the BIMproxy window</param>
    /// <returns>The ribbon badge kind</returns>
    public static RibbonBadgeKind ResolveRibbonBadge(
        ConnectionState connection,
        UiState? activeState,
        bool needsUser,
        bool hasUnreadError)
    {
        if (needsUser || activeState == UiState.ConfirmationNeeded)
        {
            return RibbonBadgeKind.Warn;
        }

        if (activeState is { } working && Describe(working).IsWorking)
        {
            return working == UiState.Queued ? RibbonBadgeKind.Warn : RibbonBadgeKind.Accent;
        }

        if (hasUnreadError)
        {
            return RibbonBadgeKind.Err;
        }

        return connection == ConnectionState.Ready ? RibbonBadgeKind.Ok : RibbonBadgeKind.None;
    }

    /// <summary>Determines the headline UI state shown in status summaries and ribbon tooltips.</summary>
    /// <param name="connection">Current connection state</param>
    /// <param name="activeState">Active call state, or null when idle</param>
    /// <param name="needsUser">True when waiting on user intervention</param>
    /// <param name="hasUnreadError">True when an unread error is pending</param>
    /// <returns>The main UI state</returns>
    public static UiState ResolveHeadlineState(
        ConnectionState connection,
        UiState? activeState,
        bool needsUser,
        bool hasUnreadError)
    {
        if (needsUser && activeState is null)
        {
            return UiState.ConfirmationNeeded;
        }

        if (activeState is { } working && Describe(working).IsWorking)
        {
            return working;
        }

        if (hasUnreadError)
        {
            return UiState.Error;
        }

        return FromConnectionState(connection);
    }
}

/// <summary>Maps MCP tool names to plain-language resource keys for the compact panel (docs/contributing/ui-design.md §8).</summary>
public static class ToolLabelCatalog
{
    private static readonly Dictionary<string, (string PastKey, string ActiveKey)> KnownTools = new(StringComparer.Ordinal)
    {
        ["list_levels"] = ("ToolPast_list_levels", "ToolActive_list_levels"),
        ["list_grids"] = ("ToolPast_list_grids", "ToolActive_list_grids"),
        ["list_phases"] = ("ToolPast_list_phases", "ToolActive_list_phases"),
        ["list_worksets"] = ("ToolPast_list_worksets", "ToolActive_list_worksets"),
        ["list_views"] = ("ToolPast_list_views", "ToolActive_list_views"),
        ["list_sheets"] = ("ToolPast_list_sheets", "ToolActive_list_sheets"),
        ["list_categories"] = ("ToolPast_list_categories", "ToolActive_list_categories"),
        ["list_links"] = ("ToolPast_list_links", "ToolActive_list_links"),
        ["get_element"] = ("ToolPast_get_element", "ToolActive_get_element"),
        ["get_parameters"] = ("ToolPast_get_parameters", "ToolActive_get_parameters"),
        ["get_selection"] = ("ToolPast_get_selection", "ToolActive_get_selection"),
        ["set_selection"] = ("ToolPast_set_selection", "ToolActive_set_selection"),
        ["get_changes_since"] = ("ToolPast_get_changes_since", "ToolActive_get_changes_since"),
        ["describe_capabilities"] = ("ToolPast_describe_capabilities", "ToolActive_describe_capabilities"),
        ["describe_tool"] = ("ToolPast_describe_tool", "ToolActive_describe_tool"),
        ["run_tool"] = ("ToolPast_run_tool", "ToolActive_run_tool"),
        ["run_write_tool"] = ("ToolPast_run_write_tool", "ToolActive_run_write_tool"),
        ["read_chain"] = ("ToolPast_read_chain", "ToolActive_read_chain"),
        ["create_sheet"] = ("ToolPast_create_sheet", "ToolActive_create_sheet"),
        ["place_view_on_sheet"] = ("ToolPast_place_view_on_sheet", "ToolActive_place_view_on_sheet"),
        ["create_schedule"] = ("ToolPast_create_schedule", "ToolActive_create_schedule"),
        ["rename_elements"] = ("ToolPast_rename_elements", "ToolActive_rename_elements"),
        ["renumber"] = ("ToolPast_renumber", "ToolActive_renumber"),
        ["modify_elements"] = ("ToolPast_modify_elements", "ToolActive_modify_elements"),
        ["execute_csharp"] = ("ToolPast_execute_csharp", "ToolActive_execute_csharp"),
        ["set_dialog_answers"] = ("ToolPast_set_dialog_answers", "ToolActive_set_dialog_answers"),
        ["describe_revit_api"] = ("ToolPast_describe_revit_api", "ToolActive_describe_revit_api"),
        ["manage_script_modules"] = ("ToolPast_manage_script_modules", "ToolActive_manage_script_modules"),
        ["dialog_answer"] = ("ToolPast_dialog_answer", "ToolActive_dialog_answer"),
        ["expert_settings"] = ("ToolPast_expert_settings", "ToolActive_expert_settings"),
        ["privacy_level"] = ("ToolPast_privacy_level", "ToolActive_privacy_level"),
        ["create_floor"] = ("ToolPast_create_floor", "ToolActive_create_floor"),
        ["create_ceiling"] = ("ToolPast_create_ceiling", "ToolActive_create_ceiling"),
        ["create_roof"] = ("ToolPast_create_roof", "ToolActive_create_roof"),
        ["create_reference_plane"] = ("ToolPast_create_reference_plane", "ToolActive_create_reference_plane"),
        ["create_opening"] = ("ToolPast_create_opening", "ToolActive_create_opening"),
        ["create_railing"] = ("ToolPast_create_railing", "ToolActive_create_railing"),
        ["edit_slab_shape"] = ("ToolPast_edit_slab_shape", "ToolActive_edit_slab_shape"),
        ["manage_parts"] = ("ToolPast_manage_parts", "ToolActive_manage_parts"),
        ["create_from_mass"] = ("ToolPast_create_from_mass", "ToolActive_create_from_mass"),
        ["modify_grid"] = ("ToolPast_modify_grid", "ToolActive_modify_grid"),
        ["manage_toposolid"] = ("ToolPast_manage_toposolid", "ToolActive_manage_toposolid"),
        ["manage_phase_filters"] = ("ToolPast_manage_phase_filters", "ToolActive_manage_phase_filters"),
        ["create_hosted_sweep"] = ("ToolPast_create_hosted_sweep", "ToolActive_create_hosted_sweep"),
        ["edit_sketch"] = ("ToolPast_edit_sketch", "ToolActive_edit_sketch"),
        ["create_room"] = ("ToolPast_create_room", "ToolActive_create_room"),
        ["create_room_separator"] = ("ToolPast_create_room_separator", "ToolActive_create_room_separator"),
        ["create_column"] = ("ToolPast_create_column", "ToolActive_create_column"),
        ["create_beam"] = ("ToolPast_create_beam", "ToolActive_create_beam"),
        ["place_instance"] = ("ToolPast_place_instance", "ToolActive_place_instance"),
        ["create_foundation"] = ("ToolPast_create_foundation", "ToolActive_create_foundation"),
        ["create_rebar"] = ("ToolPast_create_rebar", "ToolActive_create_rebar"),
        ["create_reinforcement"] = ("ToolPast_create_reinforcement", "ToolActive_create_reinforcement"),
        ["create_framing_system"] = ("ToolPast_create_framing_system", "ToolActive_create_framing_system"),
        ["create_structural_joint"] = ("ToolPast_create_structural_joint", "ToolActive_create_structural_joint"),
        ["list_rebar"] = ("ToolPast_list_rebar", "ToolActive_list_rebar"),
        ["list_structural_loads"] = ("ToolPast_list_structural_loads", "ToolActive_list_structural_loads"),
        ["structural_loads"] = ("ToolPast_structural_loads", "ToolActive_structural_loads"),
        ["analyze_structural_connections"] = ("ToolPast_analyze_structural_connections", "ToolActive_analyze_structural_connections"),
        ["create_line_based"] = ("ToolPast_create_line_based", "ToolActive_create_line_based"),
        ["create_direct_shape"] = ("ToolPast_create_direct_shape", "ToolActive_create_direct_shape"),
        ["list_view_filters"] = ("ToolPast_list_view_filters", "ToolActive_list_view_filters"),
        ["create_view_filter"] = ("ToolPast_create_view_filter", "ToolActive_create_view_filter"),
        ["apply_view_filter"] = ("ToolPast_apply_view_filter", "ToolActive_apply_view_filter"),
        ["override_graphics"] = ("ToolPast_override_graphics", "ToolActive_override_graphics"),
        ["set_view_range"] = ("ToolPast_set_view_range", "ToolActive_set_view_range"),
        ["set_crop_region"] = ("ToolPast_set_crop_region", "ToolActive_set_crop_region"),
        ["place_legend_component"] = ("ToolPast_place_legend_component", "ToolActive_place_legend_component"),
        ["list_materials"] = ("ToolPast_list_materials", "ToolActive_list_materials"),
        ["manage_materials"] = ("ToolPast_manage_materials", "ToolActive_manage_materials"),
        ["assign_material"] = ("ToolPast_assign_material", "ToolActive_assign_material"),
        ["material_takeoff"] = ("ToolPast_material_takeoff", "ToolActive_material_takeoff"),
        ["list_family_files"] = ("ToolPast_list_family_files", "ToolActive_list_family_files"),
        ["load_family"] = ("ToolPast_load_family", "ToolActive_load_family"),
        ["edit_family"] = ("ToolPast_edit_family", "ToolActive_edit_family"),
        ["manage_types"] = ("ToolPast_manage_types", "ToolActive_manage_types"),
        ["purge_unused"] = ("ToolPast_purge_unused", "ToolActive_purge_unused"),
        ["list_parameter_definitions"] = ("ToolPast_list_parameter_definitions", "ToolActive_list_parameter_definitions"),
        ["manage_project_parameters"] = ("ToolPast_manage_project_parameters", "ToolActive_manage_project_parameters"),
        ["manage_shared_parameters"] = ("ToolPast_manage_shared_parameters", "ToolActive_manage_shared_parameters"),
        ["manage_global_parameters"] = ("ToolPast_manage_global_parameters", "ToolActive_manage_global_parameters"),
        ["find_clashes"] = ("ToolPast_find_clashes", "ToolActive_find_clashes"),
        ["find_elements_in_volume"] = ("ToolPast_find_elements_in_volume", "ToolActive_find_elements_in_volume"),
        ["measure"] = ("ToolPast_measure", "ToolActive_measure"),
        ["model_statistics"] = ("ToolPast_model_statistics", "ToolActive_model_statistics"),
        ["audit_families"] = ("ToolPast_audit_families", "ToolActive_audit_families"),
        ["manage_energy_settings"] = ("ToolPast_manage_energy_settings", "ToolActive_manage_energy_settings"),
        ["get_relationships"] = ("ToolPast_get_relationships", "ToolActive_get_relationships"),
        ["preview_change_impact"] = ("ToolPast_preview_change_impact", "ToolActive_preview_change_impact"),
        ["find_duplicates"] = ("ToolPast_find_duplicates", "ToolActive_find_duplicates"),
        ["get_room_boundaries"] = ("ToolPast_get_room_boundaries", "ToolActive_get_room_boundaries"),
        ["compute_room_finishes"] = ("ToolPast_compute_room_finishes", "ToolActive_compute_room_finishes"),
        ["create_rooms_in_closed_areas"] = ("ToolPast_create_rooms_in_closed_areas", "ToolActive_create_rooms_in_closed_areas"),
        ["list_areas"] = ("ToolPast_list_areas", "ToolActive_list_areas"),
        ["manage_areas"] = ("ToolPast_manage_areas", "ToolActive_manage_areas"),
        ["list_color_fill_schemes"] = ("ToolPast_list_color_fill_schemes", "ToolActive_list_color_fill_schemes"),
        ["manage_color_fill"] = ("ToolPast_manage_color_fill", "ToolActive_manage_color_fill"),
        ["list_spaces"] = ("ToolPast_list_spaces", "ToolActive_list_spaces"),
        ["manage_spaces"] = ("ToolPast_manage_spaces", "ToolActive_manage_spaces"),
        ["save_document"] = ("ToolPast_save_document", "ToolActive_save_document"),
        ["checkpoint"] = ("ToolPast_checkpoint", "ToolActive_checkpoint"),
        ["open_document"] = ("ToolPast_open_document", "ToolActive_open_document"),
        ["new_document"] = ("ToolPast_new_document", "ToolActive_new_document"),
        ["close_document"] = ("ToolPast_close_document", "ToolActive_close_document"),
        ["manage_units"] = ("ToolPast_manage_units", "ToolActive_manage_units"),
        ["manage_printing"] = ("ToolPast_manage_printing", "ToolActive_manage_printing"),
        ["list_recent_documents"] = ("ToolPast_list_recent_documents", "ToolActive_list_recent_documents"),
        ["set_project_info"] = ("ToolPast_set_project_info", "ToolActive_set_project_info"),
        ["manage_selections"] = ("ToolPast_manage_selections", "ToolActive_manage_selections"),
        ["manage_groups"] = ("ToolPast_manage_groups", "ToolActive_manage_groups"),
        ["create_mep_curve"] = ("ToolPast_create_mep_curve", "ToolActive_create_mep_curve"),
        ["connect_mep"] = ("ToolPast_connect_mep", "ToolActive_connect_mep"),
        ["place_mep_family"] = ("ToolPast_place_mep_family", "ToolActive_place_mep_family"),
        ["set_system_classification"] = ("ToolPast_set_system_classification", "ToolActive_set_system_classification"),
        ["modify_mep"] = ("ToolPast_modify_mep", "ToolActive_modify_mep"),
        ["manage_electrical"] = ("ToolPast_manage_electrical", "ToolActive_manage_electrical"),
        ["list_mep_systems"] = ("ToolPast_list_mep_systems", "ToolActive_list_mep_systems"),
        ["analyze_mep_network"] = ("ToolPast_analyze_mep_network", "ToolActive_analyze_mep_network"),
        ["find_mep_issues"] = ("ToolPast_find_mep_issues", "ToolActive_find_mep_issues"),
        ["get_connectors"] = ("ToolPast_get_connectors", "ToolActive_get_connectors"),
        ["get_panel_schedule"] = ("ToolPast_get_panel_schedule", "ToolActive_get_panel_schedule"),
        ["set_view_properties"] = ("ToolPast_set_view_properties", "ToolActive_set_view_properties"),
        ["manage_view_templates"] = ("ToolPast_manage_view_templates", "ToolActive_manage_view_templates"),
        ["create_view_special"] = ("ToolPast_create_view_special", "ToolActive_create_view_special"),
        ["show_elements"] = ("ToolPast_show_elements", "ToolActive_show_elements"),
        ["report_task"] = ("ToolPast_report_task", "ToolActive_report_task"),
        ["manage_sheets"] = ("ToolPast_manage_sheets", "ToolActive_manage_sheets"),
        ["analyze_sheet_layout"] = ("ToolPast_analyze_sheet_layout", "ToolActive_analyze_sheet_layout"),
        ["manage_view_sets"] = ("ToolPast_manage_view_sets", "ToolActive_manage_view_sets"),
        ["list_export_settings"] = ("ToolPast_list_export_settings", "ToolActive_list_export_settings"),
        ["export"] = ("ToolPast_export", "ToolActive_export"),
        ["manage_links"] = ("ToolPast_manage_links", "ToolActive_manage_links"),
        ["get_coordinates"] = ("ToolPast_get_coordinates", "ToolActive_get_coordinates"),
        ["set_coordinates"] = ("ToolPast_set_coordinates", "ToolActive_set_coordinates"),
        ["assign_worksets"] = ("ToolPast_assign_worksets", "ToolActive_assign_worksets"),
        ["manage_worksets"] = ("ToolPast_manage_worksets", "ToolActive_manage_worksets"),
        ["central_model"] = ("ToolPast_central_model", "ToolActive_central_model"),
        ["manage_export_setups"] = ("ToolPast_manage_export_setups", "ToolActive_manage_export_setups"),
        ["create_stairs"] = ("ToolPast_create_stairs", "ToolActive_create_stairs"),
        ["tag_elements"] = ("ToolPast_tag_elements", "ToolActive_tag_elements"),
        ["create_text_note"] = ("ToolPast_create_text_note", "ToolActive_create_text_note"),
        ["create_dimension"] = ("ToolPast_create_dimension", "ToolActive_create_dimension"),
        ["find_annotation_gaps"] = ("ToolPast_find_annotation_gaps", "ToolActive_find_annotation_gaps"),
        ["clean_annotations"] = ("ToolPast_clean_annotations", "ToolActive_clean_annotations"),
        ["draw_detail"] = ("ToolPast_draw_detail", "ToolActive_draw_detail"),
        ["list_revisions"] = ("ToolPast_list_revisions", "ToolActive_list_revisions"),
        ["manage_revisions"] = ("ToolPast_manage_revisions", "ToolActive_manage_revisions"),
        ["list_line_styles"] = ("ToolPast_list_line_styles", "ToolActive_list_line_styles"),
        ["manage_line_styles"] = ("ToolPast_manage_line_styles", "ToolActive_manage_line_styles"),
        ["list_fill_patterns"] = ("ToolPast_list_fill_patterns", "ToolActive_list_fill_patterns"),
        ["manage_fill_patterns"] = ("ToolPast_manage_fill_patterns", "ToolActive_manage_fill_patterns"),
        ["list_keynotes"] = ("ToolPast_list_keynotes", "ToolActive_list_keynotes"),
        ["reload_keynotes"] = ("ToolPast_reload_keynotes", "ToolActive_reload_keynotes"),
        ["qa_check"] = ("ToolPast_qa_check", "ToolActive_qa_check"),
        ["get_project_rules"] = ("ToolPast_get_project_rules", "ToolActive_get_project_rules"),
        ["check_naming"] = ("ToolPast_check_naming", "ToolActive_check_naming"),
        ["get_view_settings"] = ("ToolPast_get_view_settings", "ToolActive_get_view_settings"),
        ["get_schedule_data"] = ("ToolPast_get_schedule_data", "ToolActive_get_schedule_data"),
        ["get_schedule_definition"] = ("ToolPast_get_schedule_definition", "ToolActive_get_schedule_definition"),
        ["edit_schedule"] = ("ToolPast_edit_schedule", "ToolActive_edit_schedule"),
        ["find_schedule_elements"] = ("ToolPast_find_schedule_elements", "ToolActive_find_schedule_elements"),
        ["query_elements"] = ("ToolPast_query_elements", "ToolActive_query_elements"),
        ["get_element_geometry"] = ("ToolPast_get_element_geometry", "ToolActive_get_element_geometry"),
        ["get_sketch"] = ("ToolPast_get_sketch", "ToolActive_get_sketch"),
        ["list_documents"] = ("ToolPast_list_documents", "ToolActive_list_documents"),
        ["get_document_info"] = ("ToolPast_get_document_info", "ToolActive_get_document_info"),
        ["list_revit_instances"] = ("ToolPast_list_revit_instances", "ToolActive_list_revit_instances"),
        ["get_model_overview"] = ("ToolPast_get_model_overview", "ToolActive_get_model_overview"),
        ["list_families"] = ("ToolPast_list_families", "ToolActive_list_families"),
        ["list_types"] = ("ToolPast_list_types", "ToolActive_list_types"),
        ["capture_view"] = ("ToolPast_capture_view", "ToolActive_capture_view"),
        ["capture_elements"] = ("ToolPast_capture_elements", "ToolActive_capture_elements"),
        ["capture_sheet"] = ("ToolPast_capture_sheet", "ToolActive_capture_sheet"),
        ["create_section"] = ("ToolPast_create_section", "ToolActive_create_section"),
        ["create_3d_view_with_section_box"] = ("ToolPast_create_3d_view_with_section_box", "ToolActive_create_3d_view_with_section_box"),
        ["delete_elements"] = ("ToolPast_delete_elements", "ToolActive_delete_elements"),
        ["set_parameters"] = ("ToolPast_set_parameters", "ToolActive_set_parameters"),
        ["apply_parameter_table"] = ("ToolPast_apply_parameter_table", "ToolActive_apply_parameter_table"),
        ["undo_action"] = ("ToolPast_undo_action", "ToolActive_undo_action"),
        ["create_level"] = ("ToolPast_create_level", "ToolActive_create_level"),
        ["modify_level"] = ("ToolPast_modify_level", "ToolActive_modify_level"),
        ["delete_level"] = ("ToolPast_delete_level", "ToolActive_delete_level"),
        ["create_grid"] = ("ToolPast_create_grid", "ToolActive_create_grid"),
        ["create_wall"] = ("ToolPast_create_wall", "ToolActive_create_wall"),
        ["modify_wall"] = ("ToolPast_modify_wall", "ToolActive_modify_wall"),
        ["get_curtain_grid"] = ("ToolPast_get_curtain_grid", "ToolActive_get_curtain_grid"),
        ["manage_curtain_wall"] = ("ToolPast_manage_curtain_wall", "ToolActive_manage_curtain_wall"),
        ["place_hosted_instance"] = ("ToolPast_place_hosted_instance", "ToolActive_place_hosted_instance"),
        ["create_view"] = ("ToolPast_create_view", "ToolActive_create_view"),
        ["rename_view"] = ("ToolPast_rename_view", "ToolActive_rename_view"),
        ["duplicate_view"] = ("ToolPast_duplicate_view", "ToolActive_duplicate_view"),
        ["apply_view_template"] = ("ToolPast_apply_view_template", "ToolActive_apply_view_template"),
        ["execute_batch"] = ("ToolPast_execute_batch", "ToolActive_execute_batch"),
        ["reveal"] = ("ToolPast_reveal", "ToolActive_reveal"),
    };

    /// <summary>Returns the resource key for a completed/past-tense plain-language label, or null when the tool is unknown.</summary>
    /// <param name="toolName">The MCP tool name</param>
    /// <returns>The resource key, or null</returns>
    public static string? GetPastLabelKey(string? toolName) =>
        toolName is not null && KnownTools.TryGetValue(toolName, out (string PastKey, string ActiveKey) entry)
            ? entry.PastKey
            : null;

    /// <summary>Returns the resource key for an active/present-participle plain-language label, or null when the tool is unknown.</summary>
    /// <param name="toolName">The MCP tool name</param>
    /// <returns>The resource key, or null</returns>
    public static string? GetActiveLabelKey(string? toolName) =>
        toolName is not null && KnownTools.TryGetValue(toolName, out (string PastKey, string ActiveKey) entry)
            ? entry.ActiveKey
            : null;

    /// <summary>Formats a fallback plain-language label when a tool is not in <see cref="KnownTools"/>.</summary>
    public static string FormatFallback(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return string.Empty;
        }

        string spaced = toolName!.Trim().Replace('_', ' ');
        return char.ToUpperInvariant(spaced[0]) + spaced.Substring(1);
    }
}
