// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;

namespace BIMproxy.Contracts.Tools.Views;

/// <summary>Arguments of <c>place_legend_component</c>.</summary>
public sealed record PlaceLegendComponentRequest : WriteRequest
{
    /// <summary>Gets the legend view.</summary>
    [Description("64-bit ElementId of the legend view (from list_views, viewType 'Legend'; duplicate_view makes a new legend).")]
    public required long ViewId { get; init; }

    /// <summary>Gets the family type.</summary>
    [Description("64-bit ElementId of a family type of a model category: furniture, doors, windows, casework, equipment... (list_types).")]
    public required long TypeId { get; init; }

    /// <summary>Gets the position.</summary>
    [Description("Centre of the component [x, y] in metres from the view origin, x right, y up.")]
    public required PlanPoint Point { get; init; }
}

/// <summary>Result of <c>place_legend_component</c>.</summary>
/// <param name="Component">The legend component placed</param>
/// <param name="Type">Its family type</param>
/// <param name="TypeName">Type name (untrusted)</param>
/// <param name="View">The legend view</param>
[Description("Legend component placed by place_legend_component.")]
public sealed record PlaceLegendComponentResult(ElementRef Component, ElementRef Type, ModelText TypeName, ElementRef View);

/// <summary>Descriptor of <c>place_legend_component</c> (toolset <c>views</c>).</summary>
public static class LegendComponentTool
{
    /// <summary>MCP name of <c>place_legend_component</c>.</summary>
    public const string Name = "place_legend_component";

    /// <summary>Gets the descriptor of <c>place_legend_component</c>.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Views,
        risk: RiskLevel.Write,
        title: "Place legend component",
        description:
            "Draws a family type (furniture, door, window, equipment...) in a legend view at a point, as a legend component. " +
            "Revit's API cannot create one, so the tool copies a legend component that already exists in the model, in any legend, " +
            "and gives it the type; the model needs at least one. Create the legend with duplicate_view, place the legend on a sheet with place_view_on_sheet. " +
            DescriptionText.WriteTail + " " + DescriptionText.NamesAreData,
        requestType: typeof(PlaceLegendComponentRequest),
        resultType: typeof(WriteResult<PlaceLegendComponentResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.typeName", DataClass.Technical)),
        typicalResponseSize: "about 300 bytes");
}
