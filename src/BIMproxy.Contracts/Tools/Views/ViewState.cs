// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Tools.Annotation;

namespace BIMproxy.Contracts.Tools.Views;

/// <summary>Sections of <c>get_view_settings</c>.</summary>
public static class ViewSettingsSections
{
    /// <summary>Settings of the view: template, phase, detail level, discipline, crop, applied filters.</summary>
    public const string View = "view";

    /// <summary>Visibility and graphic overrides of every category in the view (paginated).</summary>
    public const string Categories = "categories";

    /// <summary>Current print setup of the document.</summary>
    public const string Print = "print";
}

/// <summary>Arguments of <c>get_view_settings</c>.</summary>
public sealed record GetViewSettingsRequest : PagedDocumentRequest
{
    /// <summary>Gets the view id.</summary>
    [Description("64-bit ElementId of a view or view template (from list_views). Omit for the view open in Revit (active document only). Not used by section 'print'.")]
    public long? ViewId { get; init; }

    /// <summary>Gets the section.</summary>
    [Description("'view' (default): template, phase, phase filter, detail level, visual style, discipline, scale, crop and the applied filters with their overrides. 'categories': visibility and graphic overrides of every category in the view, paginated. 'print': the current print setup of the document (paper, orientation, zoom).")]
    [AllowedStringValues(ViewSettingsSections.View, ViewSettingsSections.Categories, ViewSettingsSections.Print)]
    public string? Section { get; init; }

    /// <summary>Gets whether only changed categories are listed.</summary>
    [Description("Section 'categories': true to list only the categories that are hidden or have graphic overrides. Default false.")]
    public bool? ChangedOnly { get; init; }
}

/// <summary>A named element of the model.</summary>
[Description("An element with its name (template, phase, phase filter).")]
public sealed record ViewNamedRef(ElementRef Element, ModelText Name);

/// <summary>Crop state of a view.</summary>
/// <param name="Min">Lower-left corner in metres: project coordinates in plans, the view frame in other views</param>
/// <param name="Max">Upper-right corner in metres, same frame as Min</param>
/// <param name="Shaped">Whether the crop is a polygon instead of a rectangle</param>
/// <param name="Active">Whether the view is cropped</param>
/// <param name="Visible">Whether the crop frame is shown</param>
[Description("Crop region state of a view.")]
public sealed record ViewCropState(bool Active, bool Visible, PlanPoint? Min, PlanPoint? Max, bool Shaped = false);

/// <summary>A filter applied to a view.</summary>
/// <param name="Overrides">Graphic overrides of the filter, or null when it has none</param>
/// <param name="Filter">The filter</param>
/// <param name="Name">Filter name (untrusted)</param>
/// <param name="Visible">Whether the filtered elements are visible</param>
/// <param name="Enabled">Whether the filter is enabled in the view</param>
[Description("A view filter applied to a view, in application order.")]
public sealed record AppliedViewFilter(ElementRef Filter, ModelText Name, bool Visible, bool Enabled, GraphicOverrides? Overrides);

/// <summary>Sun settings of a view.</summary>
/// <param name="Type">stillImage, singleDay, multiDay or lighting</param>
/// <param name="Start">Start, or the moment of a still image, UTC</param>
/// <param name="End">End of a study, UTC</param>
/// <param name="Azimuth">Azimuth in degrees</param>
/// <param name="Altitude">Altitude in degrees</param>
[Description("Sun settings of a view.")]
public sealed record ViewSunInfo(string Type, string Start, string End, double Azimuth, double Altitude);

/// <summary>Display of a link in a view.</summary>
/// <param name="LinkId">64-bit id of the link instance</param>
/// <param name="Mode">byHostView, byLinkView or custom</param>
/// <param name="DetailLevel">Own detail level of a custom link (Revit 2025 or later), or null</param>
/// <param name="LinkedViewId">64-bit id of the view of the linked model, or null</param>
[Description("How a linked model is displayed in a view.")]
public sealed record ViewLinkDisplay(long LinkId, string Mode, long? LinkedViewId, string? DetailLevel = null);

/// <summary>The settings of one view.</summary>
/// <param name="Template">The view template applied, or null</param>
/// <param name="Scale">Scale denominator 1:N, or null when not applicable</param>
/// <param name="DetailLevel">coarse, medium or fine, or null when not applicable</param>
/// <param name="VisualStyle">Visual style, or null when not applicable</param>
/// <param name="Discipline">View discipline, or null when not applicable</param>
/// <param name="Phase">Phase of the view, or null (templates, views without phase)</param>
/// <param name="PhaseFilter">Phase filter of the view, or null</param>
/// <param name="Crop">Crop state, or null when the view cannot be cropped</param>
/// <param name="SectionBox">Whether the section box is active (3D views), or null</param>
/// <param name="View">The view</param>
/// <param name="Name">View name (untrusted)</param>
/// <param name="ViewType">Revit <c>ViewType</c> enum name</param>
/// <param name="IsTemplate">Whether the view is a view template</param>
/// <param name="IsActive">Whether the view is the one open in Revit</param>
/// <param name="GraphicsOverridesAllowed">Whether the view supports category and filter overrides</param>
/// <param name="Filters">Filters applied, in order</param>
/// <param name="Shadows">Whether shadows are shown, or null when not applicable</param>
/// <param name="SunPath">Whether the sun path is shown, or null when not applicable</param>
/// <param name="Sun">Sun settings, or null when not applicable</param>
/// <param name="Links">Display of the links that have overrides in the view</param>
[Description("Settings of a view or view template.")]
public sealed record ViewSettingsInfo(
    ElementRef View,
    ModelText Name,
    string ViewType,
    bool IsTemplate,
    bool IsActive,
    ViewNamedRef? Template,
    int? Scale,
    string? DetailLevel,
    string? VisualStyle,
    string? Discipline,
    ViewNamedRef? Phase,
    ViewNamedRef? PhaseFilter,
    ViewCropState? Crop,
    bool? SectionBox,
    bool GraphicsOverridesAllowed,
    IReadOnlyList<AppliedViewFilter> Filters,
    bool? Shadows = null,
    bool? SunPath = null,
    ViewSunInfo? Sun = null,
    IReadOnlyList<ViewLinkDisplay>? Links = null);

/// <summary>Visibility and overrides of one category in a view.</summary>
/// <param name="Overrides">Graphic overrides of the category, or null when it has none</param>
/// <param name="Category">The category</param>
/// <param name="Hidden">Whether the category is hidden in the view</param>
[Description("Visibility and graphic overrides of a category in a view.")]
public sealed record ViewCategoryState(CategoryRef Category, bool Hidden, GraphicOverrides? Overrides);

/// <summary>The current print setup of a document.</summary>
/// <param name="SettingName">Name of the saved print setting, or null when in session</param>
/// <param name="PrintRange">Revit <c>PrintRange</c> name: Current, Visible or Select</param>
/// <param name="PaperSize">Paper size name (untrusted)</param>
/// <param name="ZoomPercent">Zoom in percent, only when zoomType is Zoom</param>
/// <param name="InSession">True when the setup is unsaved ("In-Session")</param>
/// <param name="SavedSettingCount">Number of saved print settings of the document</param>
/// <param name="Orientation">Auto, Landscape or Portrait</param>
/// <param name="ZoomType">FitToPage or Zoom</param>
/// <param name="PaperPlacement">Center, LowerLeft or Margins</param>
/// <param name="MarginType">UserDefined, PrinterLimit or NoMargin</param>
/// <param name="ColorDepth">BlackLine, GrayScale or Color</param>
/// <param name="RasterQuality">Low, Medium, High or Presentation</param>
/// <param name="HiddenLineViews">VectorProcessing or RasterProcessing</param>
/// <param name="HideCropBoundaries">Crop boundaries are not printed</param>
/// <param name="HideScopeBoxes">Scope boxes are not printed</param>
/// <param name="HideReferenceWorkPlanes">Reference and work planes are not printed</param>
/// <param name="HideUnreferencedViewTags">Unreferenced view tags are not printed</param>
/// <param name="ViewLinksInBlue">View links are printed in blue</param>
[Description("Print setup of the document: the one Revit has now, or one just saved by manage_printing.")]
public sealed record PrintSettingsInfo(
    bool InSession,
    ModelText? SettingName,
    int SavedSettingCount,
    string PrintRange,
    ModelText? PaperSize,
    string? Orientation,
    string? ZoomType,
    int? ZoomPercent,
    string? PaperPlacement,
    string? MarginType,
    string? ColorDepth,
    string? RasterQuality,
    string? HiddenLineViews,
    bool? HideCropBoundaries,
    bool? HideScopeBoxes,
    bool? HideReferenceWorkPlanes,
    bool? HideUnreferencedViewTags,
    bool? ViewLinksInBlue);

/// <summary>Result of <c>get_view_settings</c>.</summary>
/// <param name="View">Settings of the view (sections 'view' and 'categories'), or null</param>
/// <param name="Categories">Categories of the view (section 'categories'), or null</param>
/// <param name="Print">Print setup (section 'print'), or null</param>
/// <param name="Section">Section returned</param>
[Description("View settings, category visibility or print setup, depending on 'section'.")]
public sealed record GetViewSettingsResult(
    string Section,
    ViewSettingsInfo? View,
    Page<ViewCategoryState>? Categories,
    PrintSettingsInfo? Print);

/// <summary>Descriptor of <c>get_view_settings</c> (toolset <c>views</c>).</summary>
public static class ViewStateTools
{
    /// <summary>MCP name of <c>get_view_settings</c>.</summary>
    public const string GetViewSettingsName = "get_view_settings";

    /// <summary>Gets the descriptor of <c>get_view_settings</c>.</summary>
    public static ToolDescriptor GetViewSettings { get; } = new(
        name: GetViewSettingsName,
        version: 1,
        toolset: Toolsets.Views,
        risk: RiskLevel.Read,
        title: "Get view settings",
        description:
            "Reads how a view looks, without changing it. Section 'view' (default): view template, phase and phase filter, detail level, " +
            "visual style, discipline, scale, crop box state (and its rectangle in metres for plans), section box of 3D views, shadows, sun path, sun and link display, and the " +
            "applied filters with visibility and graphic overrides. Section 'categories': visibility and graphic overrides of every " +
            "category in the view (hidden, line colours and weights, fill colours, transparency, halftone), paginated (100 per page, " +
            "500 maximum), optionally only the changed ones. Section 'print': the current print setup of the document (paper size, " +
            "orientation, zoom, placement, quality); it does not depend on a view. 'viewId' defaults to the view open in Revit. " +
            "Change the settings with set_view_properties, apply_view_filter, override_graphics and set_crop_region. " +
            DescriptionText.ReadOnly + " " + DescriptionText.NamesAreData,
        requestType: typeof(GetViewSettingsRequest),
        resultType: typeof(GetViewSettingsResult),
        modelFields:
        [
            new("document.title", DataClass.FilePath),
            new("data.view.name", DataClass.Technical),
            new("data.view.template.name", DataClass.Technical),
            new("data.view.phase.name", DataClass.Technical),
            new("data.view.phaseFilter.name", DataClass.Technical),
            new("data.view.filters[].name", DataClass.Technical),
            new("data.categories.items[].category.name", DataClass.Technical),
            new("data.print.settingName", DataClass.Technical),
            new("data.print.paperSize", DataClass.Technical),
        ],
        typicalResponseSize: "about 150 bytes per category, 600 bytes for the view");
}
