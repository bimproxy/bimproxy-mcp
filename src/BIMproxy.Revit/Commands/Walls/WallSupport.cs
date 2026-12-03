// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>
/// Shared wall helpers for <c>create_wall</c> and <c>modify_wall</c>: basic <see cref="WallType"/> resolution
/// (with privacy-safe listing of available types on error), level resolution, location-line mapping, and
/// project-frame <see cref="WallSummary"/> extraction.
/// </summary>
internal static class WallSupport
{
    private const int MaxListedTypes = 50;

    /// <summary>Resolves a basic <see cref="WallType"/> from <paramref name="typeId"/> or <paramref name="typeName"/>.</summary>
    /// <param name="document">Target Revit document.</param>
    /// <param name="text">Model text factory (for privacy-safe error details).</param>
    /// <param name="typeId">Optional 64-bit WallType id.</param>
    /// <param name="typeName">Optional case-insensitive WallType name (already alias-rehydrated).</param>
    /// <param name="required">True for <c>create_wall</c> (one of typeId/typeName required); false for <c>modify_wall</c>.</param>
    /// <param name="allowSpecialKinds">True to also accept curtain and stacked wall types (<c>create_wall</c>).</param>
    /// <returns>The resolved basic <see cref="WallType"/>, or null when not required and neither argument was provided.</returns>
    public static WallType? ResolveBasicWallType(
        Document document,
        ModelTextFactory text,
        long? typeId,
        string? typeName,
        bool required,
        bool allowSpecialKinds = false)
    {
        bool hasId = typeId is not null;
        bool hasName = typeName is not null;

        if (hasId && hasName)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify either 'typeId' or 'typeName', not both.",
                "Pass only one of 'typeId' or 'typeName'.");
        }

        if (!hasId && !hasName)
        {
            if (!required)
            {
                return null;
            }

            List<WallType> available = CollectBasicWallTypes(document, allowSpecialKinds);
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A wall type is required: specify 'typeId' or 'typeName'.",
                "Pick one of the available basic wall types in details.availableTypes (or call list_types with category 'OST_Walls').",
                BuildAvailableTypesDetails(available, text));
        }

        using var elementCollector1 = new FilteredElementCollector(document);
        List<WallType> allWallTypes = elementCollector1
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .ToList();

        List<WallType> basicWallTypes = allWallTypes
            .Where(wt => IsSelectable(wt, allowSpecialKinds))
            .OrderBy(static wt => wt.Name, StringComparer.Ordinal)
            .ThenBy(static wt => RevitElements.ToInt64(wt.Id))
            .ToList();

        if (hasId)
        {
            if (typeId!.Value <= 0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'typeId' must be a positive 64-bit integer.",
                    "Pick one of the available basic wall types in details.availableTypes.",
                    BuildAvailableTypesDetails(basicWallTypes, text));
            }

            Element? element = document.GetElement(new ElementId(typeId.Value));
            if (element is not WallType wallType)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The requested 'typeId' was not found or is not a wall type.",
                    "Pick one of the available basic wall types in details.availableTypes (or call list_types with category 'OST_Walls').",
                    BuildAvailableTypesDetails(basicWallTypes, text, ("requestedTypeId", typeId.Value.ToString(CultureInfo.InvariantCulture))));
            }

            if (!IsSelectable(wallType, allowSpecialKinds))
            {
                EnsureSupportedWallType(wallType, basicWallTypes, text);
            }

            return wallType;
        }

        string trimmedName = typeName!.Trim();
        if (trimmedName.Length == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeName' must not be empty.",
                "Pick one of the available basic wall types in details.availableTypes.",
                BuildAvailableTypesDetails(basicWallTypes, text));
        }

        List<WallType> basicMatches = basicWallTypes
            .Where(wt => string.Equals(wt.Name, trimmedName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (basicMatches.Count == 1)
        {
            return basicMatches[0];
        }

        if (basicMatches.Count > 1)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Multiple basic wall types match 'typeName'.",
                "Pass 'typeId' to disambiguate using one of the ids listed in details.availableTypes.",
                BuildAvailableTypesDetails(basicMatches, text));
        }

        WallType? unsupportedMatch = allWallTypes.FirstOrDefault(
            wt => !IsSelectable(wt, allowSpecialKinds) && string.Equals(wt.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
        if (unsupportedMatch is not null)
        {
            EnsureSupportedWallType(unsupportedMatch, basicWallTypes, text);
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "No basic wall type matches the requested 'typeName'.",
            "Pick one of the available basic wall types in details.availableTypes (or call list_types with category 'OST_Walls').",
            BuildAvailableTypesDetails(basicWallTypes, text));
    }

    /// <summary>Ensures a wall type is a supported basic wall type (rejects curtain and stacked walls).</summary>
    /// <param name="wallType">Candidate wall type.</param>
    /// <param name="basicWallTypes">Available basic wall types for error reporting.</param>
    /// <param name="text">Model text factory.</param>
    public static void EnsureSupportedWallType(WallType wallType, IReadOnlyList<WallType> basicWallTypes, ModelTextFactory text)
    {
        if (wallType.Kind == WallKind.Basic)
        {
            return;
        }

        string message = wallType.Kind == WallKind.Curtain
            ? "Curtain wall types are not supported by wall creation/modification tools."
            : "Only Basic wall types are supported (stacked or special wall types are not supported).";

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            message,
            "Pick one of the available basic wall types in details.availableTypes.",
            BuildAvailableTypesDetails(basicWallTypes, text, ("wallKind", wallType.Kind.ToString())));
    }

    /// <summary>Resolves a <see cref="Level"/> by 64-bit id or throws a clear <see cref="ErrorCodes.InvalidArguments"/> error.</summary>
    /// <param name="document">Target Revit document.</param>
    /// <param name="levelId">64-bit Level ElementId.</param>
    /// <param name="parameterName">JSON parameter name (<c>baseLevelId</c> or <c>topLevelId</c>).</param>
    /// <returns>The resolved level.</returns>
    public static Level ResolveLevel(Document document, long levelId, string parameterName)
    {
        if (levelId <= 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' must be a positive 64-bit integer.",
                "Call list_levels to obtain valid level ids.");
        }

        Element? element = document.GetElement(new ElementId(levelId));
        if (element is not Level level)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The requested '" + parameterName + "' was not found or is not a Level.",
                "Call list_levels to inspect the levels of this document.",
                ErrorDetails.Technical((parameterName, levelId.ToString(CultureInfo.InvariantCulture))));
        }

        return level;
    }

    /// <summary>Maps a canonical location line string to <see cref="WallLocationLine"/>.</summary>
    /// <param name="canonical">Canonical snake_case location line identifier.</param>
    /// <returns>The Revit enum value.</returns>
    public static WallLocationLine ToRevitLocationLine(string canonical) => canonical switch
    {
        WallLocationLines.WallCenterline => WallLocationLine.WallCenterline,
        WallLocationLines.CoreCenterline => WallLocationLine.CoreCenterline,
        WallLocationLines.FinishFaceExterior => WallLocationLine.FinishFaceExterior,
        WallLocationLines.FinishFaceInterior => WallLocationLine.FinishFaceInterior,
        WallLocationLines.CoreExterior => WallLocationLine.CoreExterior,
        WallLocationLines.CoreInterior => WallLocationLine.CoreInterior,
        _ => WallLocationLine.WallCenterline,
    };

    /// <summary>Maps a Revit <see cref="WallLocationLine"/> enum value to its canonical snake_case identifier.</summary>
    /// <param name="locationLine">Revit enum value.</param>
    /// <returns>Canonical identifier.</returns>
    public static string FromRevitLocationLine(WallLocationLine locationLine) => locationLine switch
    {
        WallLocationLine.WallCenterline => WallLocationLines.WallCenterline,
        WallLocationLine.CoreCenterline => WallLocationLines.CoreCenterline,
        WallLocationLine.FinishFaceExterior => WallLocationLines.FinishFaceExterior,
        WallLocationLine.FinishFaceInterior => WallLocationLines.FinishFaceInterior,
        WallLocationLine.CoreExterior => WallLocationLines.CoreExterior,
        WallLocationLine.CoreInterior => WallLocationLines.CoreInterior,
        _ => WallLocationLines.WallCenterline,
    };

    /// <summary>Builds a <see cref="WallSummary"/> for <paramref name="wall"/> with its location line in project coordinates.</summary>
    /// <param name="document">Target document.</param>
    /// <param name="wall">Revit wall.</param>
    /// <param name="projectFrame">Resolved <c>project</c> coordinate frame.</param>
    /// <param name="text">Model text factory.</param>
    /// <returns>The wall summary.</returns>
    public static WallSummary BuildSummary(
        Document document,
        Wall wall,
        ResolvedCoordinateFrame projectFrame,
        ModelTextFactory text)
    {
        WallType wallType = wall.WallType;

        ElementId baseLevelId = wall.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() ?? wall.LevelId;
        Element? baseLevelElement = baseLevelId != ElementId.InvalidElementId ? document.GetElement(baseLevelId) : null;
        ElementRef baseLevelRef = baseLevelElement is not null
            ? RevitElements.ToRef(baseLevelElement)
            : new ElementRef(RevitElements.ToInt64(baseLevelId), string.Empty);

        ElementId topLevelId = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.AsElementId() ?? ElementId.InvalidElementId;
        ElementRef? topLevelRef = null;
        double? topOffsetMetres = null;
        if (topLevelId != ElementId.InvalidElementId && document.GetElement(topLevelId) is Level topLevel)
        {
            topLevelRef = RevitElements.ToRef(topLevel);
            double topOffsetFeet = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)?.AsDouble() ?? 0.0;
            topOffsetMetres = FeetToRoundedMetres(topOffsetFeet);
        }

        double baseOffsetFeet = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0.0;
        double heightFeet = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0.0;
        bool structural = (wall.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT)?.AsInteger() ?? 0) != 0;
        int locationLineRaw = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsInteger() ?? (int)WallLocationLine.WallCenterline;
        string locationLine = FromRevitLocationLine((WallLocationLine)locationLineRaw);

        CurveSummary locationCurve = ExtractLocationCurve(wall, projectFrame);

        return new WallSummary(
            Element: RevitElements.ToRef(wall),
            TypeId: RevitElements.ToRef(wallType),
            TypeName: text.Create(wallType.Name, DataClass.Technical),
            BaseLevelId: baseLevelRef,
            TopLevelId: topLevelRef,
            BaseOffset: FeetToRoundedMetres(baseOffsetFeet),
            TopOffset: topOffsetMetres,
            Height: FeetToRoundedMetres(heightFeet),
            Width: FeetToRoundedMetres(wall.Width),
            Structural: structural,
            LocationLine: locationLine,
            Flipped: wall.Flipped,
            LocationCurve: locationCurve);
    }

    /// <summary>Converts internal feet to rounded metres.</summary>
    /// <param name="feet">Length in Revit internal feet.</param>
    /// <returns>Rounded length in metres.</returns>
    public static double FeetToRoundedMetres(double feet) =>
        RevitUnits.ToRoundedMetres(feet);

    /// <summary>Converts metres to Revit internal feet.</summary>
    /// <param name="metres">Length in metres.</param>
    /// <returns>Length in Revit internal feet.</returns>
    public static double MetresToFeet(double metres) =>
        RevitUnits.ToFeet(metres);

    private static CurveSummary ExtractLocationCurve(Wall wall, ResolvedCoordinateFrame projectFrame)
    {
        if (wall.Location is LocationCurve { Curve: { } curve })
        {
            if (curve is Line line && line.IsBound)
            {
                Point3D start = ResolvedCoordinateFrame.FeetToRoundedMetres(projectFrame.InternalToFrame.OfPoint(line.GetEndPoint(0)));
                Point3D end = ResolvedCoordinateFrame.FeetToRoundedMetres(projectFrame.InternalToFrame.OfPoint(line.GetEndPoint(1)));
                return new CurveSummary(CurveKinds.Line, Points: [start, end]);
            }

            if (curve is Arc arc)
            {
                Point3D center = ResolvedCoordinateFrame.FeetToRoundedMetres(projectFrame.InternalToFrame.OfPoint(arc.Center));
                double radius = FeetToRoundedMetres(arc.Radius);
                Point3D start = ResolvedCoordinateFrame.FeetToRoundedMetres(projectFrame.InternalToFrame.OfPoint(arc.GetEndPoint(0)));
                Point3D end = ResolvedCoordinateFrame.FeetToRoundedMetres(projectFrame.InternalToFrame.OfPoint(arc.GetEndPoint(1)));
                return new CurveSummary(CurveKinds.Arc, Center: center, Radius: radius, Start: start, End: end);
            }

            if (curve.IsBound)
            {
                IList<XYZ> raw = curve.Tessellate();
                var pts = new Point3D[raw.Count];
                for (int i = 0; i < raw.Count; i++)
                {
                    pts[i] = ResolvedCoordinateFrame.FeetToRoundedMetres(projectFrame.InternalToFrame.OfPoint(raw[i]));
                }

                return new CurveSummary(CurveKinds.Polyline, Points: pts);
            }
        }

        return new CurveSummary(CurveKinds.Line, Points: []);
    }

    private static bool IsSelectable(WallType wallType, bool allowSpecialKinds) =>
        wallType.Kind == WallKind.Basic || (allowSpecialKinds && wallType.Kind is WallKind.Curtain or WallKind.Stacked);

    private static List<WallType> CollectBasicWallTypes(Document document, bool allowSpecialKinds)
    {
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .Where(wt => IsSelectable(wt, allowSpecialKinds))
            .OrderBy(static wt => wt.Name, StringComparer.Ordinal)
            .ThenBy(static wt => RevitElements.ToInt64(wt.Id))
            .ToList();
    }

    private static Dictionary<string, ModelText> BuildAvailableTypesDetails(
        IReadOnlyList<WallType> basicWallTypes,
        ModelTextFactory text,
        params (string Key, string Value)[] extraTechnical)
    {
        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal);
        foreach ((string key, string value) in extraTechnical)
        {
            details[key] = new ModelText(value, false, DataClass.Technical);
        }

        int shown = Math.Min(basicWallTypes.Count, MaxListedTypes);
        string formatted = shown == 0
            ? "(none)"
            : string.Join(
                ", ",
                basicWallTypes
                    .Take(shown)
                    .Select(static wt => string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} (id {1})",
                        wt.Name,
                        RevitElements.ToInt64(wt.Id))));

        if (basicWallTypes.Count > shown)
        {
            formatted += string.Format(
                CultureInfo.InvariantCulture,
                " (+{0} more; call list_types with category 'OST_Walls')",
                basicWallTypes.Count - shown);
        }

        details["availableTypes"] = text.Create(formatted, DataClass.Technical);
        details["availableTypeCount"] = new ModelText(basicWallTypes.Count.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical);
        return details;
    }
}
