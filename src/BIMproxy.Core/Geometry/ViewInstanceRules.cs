// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Geometry;

/// <summary>How <c>place_instance</c> places a family type.</summary>
public enum ViewInstanceKind
{
    /// <summary>A model family, on a level or a host face.</summary>
    Model = 0,

    /// <summary>A detail component or annotation symbol at a point of a view.</summary>
    Point = 1,

    /// <summary>A line-based detail component along a line of a view.</summary>
    Line = 2,
}

/// <summary>
/// Argument rules of <c>place_instance</c> for view-specific families (detail components, annotation symbols) that do
/// not need Revit. Placement types and view types are the names of the Revit enums.
/// </summary>
public static class ViewInstanceRules
{
    private const string DetailComponents = "OST_DetailComponents";
    private const string GenericAnnotations = "OST_GenericAnnotation";

    /// <summary>Checks the arguments against the family and tells how its instance is placed.</summary>
    /// <param name="placementType">Name of the <c>FamilyPlacementType</c> of the family</param>
    /// <param name="category">Built-in category of the family, for example <c>OST_DetailComponents</c></param>
    /// <param name="hasView">Whether 'viewId' was given</param>
    /// <param name="hasLevel">Whether 'levelId' was given</param>
    /// <param name="hasHostOrFace">Whether 'hostId' or 'face' was given</param>
    /// <param name="hasEnd">Whether 'end' was given</param>
    /// <param name="offset">Offset in metres (0 when omitted)</param>
    /// <param name="rotation">Rotation in degrees (0 when omitted)</param>
    public static ViewInstanceKind Check(string placementType, string category, bool hasView, bool hasLevel, bool hasHostOrFace, bool hasEnd, double offset, double rotation)
    {
        ViewInstanceKind kind = placementType switch
        {
            "ViewBased" => ViewInstanceKind.Point,
            "CurveBasedDetail" => ViewInstanceKind.Line,
            _ => ViewInstanceKind.Model,
        };

        if (kind == ViewInstanceKind.Model)
        {
            if (hasView)
            {
                throw Invalid("'viewId' applies to detail components and annotation symbols only.", "Omit 'viewId' and pass 'levelId' to place this family in the model.");
            }

            if (hasEnd)
            {
                throw Invalid("'end' applies to line-based detail components only.", "Omit 'end'. Line-based model families: use create_line_based.");
            }

            if (!hasLevel)
            {
                throw Invalid("'levelId' is required for a model family.", "Call list_levels and pass the level of the instance.");
            }

            return kind;
        }

        if (kind == ViewInstanceKind.Point && category is not (DetailComponents or GenericAnnotations))
        {
            if (category.EndsWith("Tags", StringComparison.Ordinal))
            {
                throw Invalid("This type is a tag.", "Use tag_elements.");
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Only detail components and generic annotation symbols are placed in a view.",
                "Pick a detail component or generic annotation type (list_types). Title blocks come with create_sheet.",
                ErrorDetails.Technical(("category", category)));
        }

        if (!hasView)
        {
            throw Invalid("This family is a detail component or annotation symbol: it is placed in a view.", "Pass 'viewId' (list_views) instead of 'levelId'.");
        }

        if (hasLevel || hasHostOrFace || offset != 0)
        {
            throw Invalid("'levelId', 'hostId', 'face' and 'offset' do not apply with 'viewId'.", "Omit them: the view places the instance.");
        }

        if (kind == ViewInstanceKind.Line)
        {
            if (!hasEnd)
            {
                throw Invalid("A line-based detail component needs 'end'.", "Pass 'end' [x, y]: the component runs from 'point' to 'end'.");
            }

            if (rotation != 0)
            {
                throw Invalid("'rotationDegrees' does not apply to a line-based detail component.", "Omit it: 'point' and 'end' set its direction.");
            }
        }
        else if (hasEnd)
        {
            throw Invalid("'end' applies to line-based detail components only.", "Omit 'end'.");
        }

        return kind;
    }

    /// <summary>
    /// Checks that a view takes the instance: plan, section, elevation, detail, drafting and legend views; a sheet for
    /// annotation symbols only.
    /// </summary>
    /// <param name="viewType">Name of the <c>ViewType</c> of the view</param>
    /// <param name="isTemplate">Whether the view is a view template</param>
    /// <param name="category">Built-in category of the family</param>
    public static void CheckView(string viewType, bool isTemplate, string category)
    {
        bool annotation = category == GenericAnnotations;
        bool accepted = !isTemplate && viewType switch
        {
            "FloorPlan" or "CeilingPlan" or "EngineeringPlan" or "AreaPlan" or "Section" or "Elevation" or "Detail" or "DraftingView" or "Legend" => true,
            "DrawingSheet" => annotation,
            _ => false,
        };
        if (accepted)
        {
            return;
        }

        string message = isTemplate
            ? "'viewId' is a view template."
            : viewType switch
            {
                "ThreeD" => "Revit places no detail components or annotation symbols in a 3D view.",
                "Schedule" or "ColumnSchedule" or "PanelSchedule" => "A schedule takes no detail components or annotation symbols.",
                "DrawingSheet" => "Revit places detail components in views, not on sheets.",
                _ => "This view takes no detail components or annotation symbols.",
            };
        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            message,
            annotation
                ? "Pick a plan, section, elevation, drafting or legend view, or a sheet (list_views, list_sheets)."
                : "Pick a plan, section, elevation, drafting or legend view (list_views).",
            ErrorDetails.Technical(("viewType", viewType)));
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
