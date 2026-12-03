// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;
using BIMproxy.Contracts.Tools.Vision;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Shared helpers of the view setup tools: property values, 3D orientation, and undo snapshots.</summary>
internal static class ViewSetupSupport
{
    /// <summary>Undo key of the simple properties of a view (detail level, visual style, discipline, phase, phase filter).</summary>
    public const string PropertiesKey = "viewProps";

    /// <summary>Undo key of the orientation of a 3D view.</summary>
    public const string OrientationKey = "orientation3d";

    /// <summary>Undo key of the section box of a 3D view.</summary>
    public const string SectionBoxKey = "sectionBox";

    /// <summary>Undo key of the position of a viewport on its sheet.</summary>
    public const string ViewportCenterKey = "viewportCenter";

    /// <summary>Parses a detail level.</summary>
    /// <param name="value">Requested value.</param>
    /// <returns>The Revit detail level.</returns>
    public static ViewDetailLevel ParseDetailLevel(string value) => value switch
    {
        ViewDetailLevels.Coarse => ViewDetailLevel.Coarse,
        ViewDetailLevels.Medium => ViewDetailLevel.Medium,
        ViewDetailLevels.Fine => ViewDetailLevel.Fine,
        _ => throw Invalid("detailLevel", "coarse, medium or fine"),
    };

    /// <summary>Formats a detail level.</summary>
    /// <param name="level">Revit detail level.</param>
    /// <returns>Lower-case name, or null when undefined.</returns>
    public static string? FormatDetailLevel(ViewDetailLevel level) => level switch
    {
        ViewDetailLevel.Coarse => ViewDetailLevels.Coarse,
        ViewDetailLevel.Medium => ViewDetailLevels.Medium,
        ViewDetailLevel.Fine => ViewDetailLevels.Fine,
        _ => null,
    };

    /// <summary>Parses a visual style.</summary>
    /// <param name="value">Requested value.</param>
    /// <returns>The Revit display style.</returns>
    public static DisplayStyle ParseVisualStyle(string value) => value switch
    {
        ViewVisualStyles.Wireframe => DisplayStyle.Wireframe,
        ViewVisualStyles.Hidden => DisplayStyle.HLR,
        ViewVisualStyles.Shaded => DisplayStyle.Shading,
        ViewVisualStyles.Consistent => DisplayStyle.FlatColors,
        ViewVisualStyles.Realistic => DisplayStyle.Realistic,
        _ => throw Invalid("visualStyle", "wireframe, hidden, shaded, consistent or realistic"),
    };

    /// <summary>Formats a visual style.</summary>
    /// <param name="style">Revit display style.</param>
    /// <returns>Lower-case name.</returns>
    public static string FormatVisualStyle(DisplayStyle style) => style switch
    {
        DisplayStyle.Wireframe => ViewVisualStyles.Wireframe,
        DisplayStyle.HLR => ViewVisualStyles.Hidden,
        DisplayStyle.Shading => ViewVisualStyles.Shaded,
        DisplayStyle.FlatColors => ViewVisualStyles.Consistent,
        DisplayStyle.Realistic => ViewVisualStyles.Realistic,
        _ => style.ToString().ToLowerInvariant(),
    };

    /// <summary>Parses a discipline.</summary>
    /// <param name="value">Requested value.</param>
    /// <returns>The Revit discipline.</returns>
    public static ViewDiscipline ParseDiscipline(string value) => value switch
    {
        ViewDisciplines.Architectural => ViewDiscipline.Architectural,
        ViewDisciplines.Structural => ViewDiscipline.Structural,
        ViewDisciplines.Mechanical => ViewDiscipline.Mechanical,
        ViewDisciplines.Electrical => ViewDiscipline.Electrical,
        ViewDisciplines.Plumbing => ViewDiscipline.Plumbing,
        ViewDisciplines.Coordination => ViewDiscipline.Coordination,
        _ => throw Invalid("discipline", "architectural, structural, mechanical, electrical, plumbing or coordination"),
    };

    /// <summary>Maps an orientation preset to the viewing direction used by the capture tools.</summary>
    /// <param name="preset">Preset name.</param>
    /// <returns>The direction name.</returns>
    public static string DirectionOf(string preset) => preset switch
    {
        ViewOrientationPresets.Top => ViewDirections.Top,
        ViewOrientationPresets.Front => ViewDirections.South,
        ViewOrientationPresets.Back => ViewDirections.North,
        ViewOrientationPresets.Left => ViewDirections.West,
        ViewOrientationPresets.Right => ViewDirections.East,
        ViewOrientationPresets.IsoNorthEast => ViewDirections.NorthEast,
        ViewOrientationPresets.IsoNorthWest => ViewDirections.NorthWest,
        ViewOrientationPresets.IsoSouthEast => ViewDirections.SouthEast,
        ViewOrientationPresets.IsoSouthWest => ViewDirections.SouthWest,
        _ => throw Invalid("orientation.preset", "top, front, back, left, right, iso_ne, iso_nw, iso_se or iso_sw"),
    };

    /// <summary>Converts a point [x, y, z] in metres, project coordinates, to an internal point.</summary>
    /// <param name="document">Document.</param>
    /// <param name="coordinates">Three numbers.</param>
    /// <param name="name">Argument name, for the error.</param>
    /// <returns>The internal point.</returns>
    public static XYZ ToInternalPoint(Document document, IReadOnlyList<double>? coordinates, string name)
    {
        if (coordinates is null || coordinates.Count != 3 || coordinates.Any(c => double.IsNaN(c) || double.IsInfinity(c) || Math.Abs(c) > 100000))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + name + "' must be [x, y, z] in metres.",
                "Pass three finite numbers in project coordinates, for example [10, 5, 1.6].");
        }

        double baseZ = BasePoint.GetProjectBasePoint(document).Position.Z;
        return StructureSupport.ToInternal(document, coordinates[0], coordinates[1], baseZ + WallSupport.MetresToFeet(coordinates[2]));
    }

    /// <summary>Builds the orientation looking from <paramref name="eye"/> to <paramref name="target"/>.</summary>
    /// <param name="eye">Eye, internal.</param>
    /// <param name="target">Target, internal.</param>
    /// <returns>The orientation.</returns>
    public static ViewOrientation3D LookAt(XYZ eye, XYZ target)
    {
        XYZ delta = target - eye;
        if (delta.GetLength() < 1e-6)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'eye' and 'target' are the same point.", "Pass two different points.");
        }

        XYZ forward = delta.Normalize();
        XYZ right = forward.CrossProduct(XYZ.BasisZ);
        XYZ up = right.GetLength() < 1e-6
            ? (forward.Z < 0 ? XYZ.BasisY : XYZ.BasisY.Negate())
            : right.Normalize().CrossProduct(forward).Normalize();
        return new ViewOrientation3D(eye, up, forward);
    }

    /// <summary>Builds the orientation of a preset, framing the model.</summary>
    /// <param name="document">Document.</param>
    /// <param name="preset">Preset name.</param>
    /// <returns>The orientation.</returns>
    public static ViewOrientation3D PresetOrientation(Document document, string preset)
    {
        string direction = DirectionOf(preset);
        (XYZ min, XYZ max) = ModelExtent(document);
        return VisionGeometry.OrientationFor(direction, min, max);
    }

    /// <summary>Records the simple properties of a view that are about to change, for undo.</summary>
    /// <param name="context">Write context.</param>
    /// <param name="view">The view.</param>
    /// <param name="detail">Whether the detail level changes.</param>
    /// <param name="style">Whether the visual style changes.</param>
    /// <param name="discipline">Whether the discipline changes.</param>
    /// <param name="phase">Whether the phase changes.</param>
    /// <param name="phaseFilter">Whether the phase filter changes.</param>
    public static void RecordProperties<TRequest>(WriteContext<TRequest> context, View view, bool detail, bool style, bool discipline, bool phase, bool phaseFilter)
        where TRequest : Contracts.Requests.WriteRequest
    {
        var state = new JsonObject();
        if (detail)
        {
            state["detail"] = (int)view.DetailLevel;
        }

        if (style)
        {
            state["style"] = (int)view.DisplayStyle;
        }

        if (discipline)
        {
            state["discipline"] = (int)view.Discipline;
        }

        if (phase)
        {
            state["phase"] = RevitElements.ToInt64(view.get_Parameter(BuiltInParameter.VIEW_PHASE)!.AsElementId());
        }

        if (phaseFilter)
        {
            state["phaseFilter"] = RevitElements.ToInt64(view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)!.AsElementId());
        }

        Record(context, view, PropertiesKey, state);
    }

    /// <summary>Records the orientation and the section box of a 3D view, for undo.</summary>
    /// <param name="context">Write context.</param>
    /// <param name="view">The 3D view.</param>
    /// <param name="orientation">Whether the orientation changes.</param>
    /// <param name="sectionBox">Whether the section box changes.</param>
    public static void RecordView3D<TRequest>(WriteContext<TRequest> context, View3D view, bool orientation, bool sectionBox)
        where TRequest : Contracts.Requests.WriteRequest
    {
        if (orientation)
        {
            // View3D.GetOrientation: since Revit 2013.
            ViewOrientation3D current = view.GetOrientation();
            Record(context, view, OrientationKey, new JsonObject
            {
                ["eye"] = Triple(current.EyePosition),
                ["up"] = Triple(current.UpDirection),
                ["forward"] = Triple(current.ForwardDirection),
            });
        }

        if (sectionBox)
        {
            // View3D.IsSectionBoxActive and GetSectionBox: since Revit 2013.
            BoundingBoxXYZ box = view.GetSectionBox();
            Record(context, view, SectionBoxKey, new JsonObject
            {
                ["active"] = view.IsSectionBoxActive,
                ["min"] = Triple(box.Min),
                ["max"] = Triple(box.Max),
                ["origin"] = Triple(box.Transform.Origin),
                ["bx"] = Triple(box.Transform.BasisX),
                ["by"] = Triple(box.Transform.BasisY),
                ["bz"] = Triple(box.Transform.BasisZ),
            });
        }
    }

    /// <summary>Records the box centre of a viewport, for undo.</summary>
    /// <param name="context">Write context.</param>
    /// <param name="viewport">The viewport.</param>
    public static void RecordViewportCenter<TRequest>(WriteContext<TRequest> context, Viewport viewport)
        where TRequest : Contracts.Requests.WriteRequest
    {
        // Viewport.GetBoxCenter: since Revit 2014.
        XYZ centre = viewport.GetBoxCenter();
        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(viewport.Id),
            viewport.UniqueId,
            UndoOperationKind.RestoreViewGraphics,
            ParameterKey: ViewportCenterKey,
            ValueKind: UndoValueKind.Text,
            StringValue: new JsonObject { ["c"] = Triple(centre) }.ToJsonString()));
    }

    /// <summary>Restores what the Record methods of this class captured.</summary>
    /// <param name="document">Document.</param>
    /// <param name="element">The view or viewport.</param>
    /// <param name="key">Undo key.</param>
    /// <param name="json">Captured state.</param>
    /// <returns>True when the key belongs to this class.</returns>
    public static bool TryRestore(Document document, Element element, string key, string json)
    {
        if (key is not (PropertiesKey or OrientationKey or SectionBoxKey or ViewportCenterKey))
        {
            return false;
        }

        if (JsonNode.Parse(json) is not JsonObject state)
        {
            return true;
        }

        switch (key)
        {
            case ViewportCenterKey when element is Viewport viewport:
                viewport.SetBoxCenter(ReadPoint((JsonArray)state["c"]!));
                break;
            case PropertiesKey when element is View view:
                RestoreProperties(document, view, state);
                break;
            case OrientationKey when element is View3D view3D:
                view3D.SetOrientation(new ViewOrientation3D(
                    ReadPoint((JsonArray)state["eye"]!),
                    ReadPoint((JsonArray)state["up"]!),
                    ReadPoint((JsonArray)state["forward"]!)));
                break;
            case SectionBoxKey when element is View3D view3D:
                var box = new BoundingBoxXYZ
                {
                    Min = ReadPoint((JsonArray)state["min"]!),
                    Max = ReadPoint((JsonArray)state["max"]!),
                    Transform = Transform.Identity,
                };
                var transform = Transform.CreateTranslation(ReadPoint((JsonArray)state["origin"]!));
                transform.BasisX = ReadPoint((JsonArray)state["bx"]!);
                transform.BasisY = ReadPoint((JsonArray)state["by"]!);
                transform.BasisZ = ReadPoint((JsonArray)state["bz"]!);
                box.Transform = transform;
                view3D.SetSectionBox(box);
                view3D.IsSectionBoxActive = (bool)state["active"]!;
                break;
        }

        return true;
    }

    private static void RestoreProperties(Document document, View view, JsonObject state)
    {
        _ = document;
        if (state["detail"] is { } detail)
        {
            view.DetailLevel = (ViewDetailLevel)(int)detail;
        }

        if (state["style"] is { } style)
        {
            view.DisplayStyle = (DisplayStyle)(int)style;
        }

        if (state["discipline"] is { } discipline)
        {
            view.Discipline = (ViewDiscipline)(int)discipline;
        }

        if (state["phase"] is { } phase)
        {
            _ = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.Set(new ElementId((long)phase));
        }

        if (state["phaseFilter"] is { } phaseFilter)
        {
            _ = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.Set(new ElementId((long)phaseFilter));
        }
    }

    private static (XYZ Min, XYZ Max) ModelExtent(Document document)
    {
        BuiltInCategory[] categories =
        [
            BuiltInCategory.OST_Walls,
            BuiltInCategory.OST_Floors,
            BuiltInCategory.OST_Roofs,
            BuiltInCategory.OST_Columns,
            BuiltInCategory.OST_StructuralColumns,
            BuiltInCategory.OST_StructuralFraming,
            BuiltInCategory.OST_Stairs,
            BuiltInCategory.OST_Ceilings,
        ];

        using var collector = new FilteredElementCollector(document);
        List<BoundingBoxXYZ> boxes = collector
            .WherePasses(new ElementMulticategoryFilter(categories))
            .WhereElementIsNotElementType()
            .Select(e => e.get_BoundingBox(null))
            .Where(b => b is not null)
            .ToList()!;
        if (boxes.Count == 0)
        {
            XYZ origin = BasePoint.GetProjectBasePoint(document).Position;
            double reach = WallSupport.MetresToFeet(10);
            return (origin - new XYZ(reach, reach, reach), origin + new XYZ(reach, reach, reach));
        }

        return (
            new XYZ(boxes.Min(b => b.Min.X), boxes.Min(b => b.Min.Y), boxes.Min(b => b.Min.Z)),
            new XYZ(boxes.Max(b => b.Max.X), boxes.Max(b => b.Max.Y), boxes.Max(b => b.Max.Z)));
    }

    private static void Record<TRequest>(WriteContext<TRequest> context, Element element, string key, JsonObject state)
        where TRequest : Contracts.Requests.WriteRequest =>
        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(element.Id),
            element.UniqueId,
            UndoOperationKind.RestoreViewGraphics,
            ParameterKey: key,
            ValueKind: UndoValueKind.Text,
            StringValue: state.ToJsonString()));

    private static JsonArray Triple(XYZ point) => new(point.X, point.Y, point.Z);

    private static XYZ ReadPoint(JsonArray a) => new((double)a[0]!, (double)a[1]!, (double)a[2]!);

    private static BimproxyException Invalid(string name, string allowed) => new(
        ErrorCodes.InvalidArguments,
        "'" + name + "' is not a supported value.",
        "Use " + allowed + ".");
}
