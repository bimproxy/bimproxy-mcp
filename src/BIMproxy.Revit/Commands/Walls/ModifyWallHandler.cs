// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>
/// <c>modify_wall</c> (core, Write): modifies 1 to 500 existing basic walls (type, height/top level, base/top offsets,
/// flip) in one atomic transaction, recording inverse undo operations and before/after changes.
/// </summary>
public sealed class ModifyWallHandler : RevitWriteHandler<ModifyWallRequest, ModifyWallResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ModifyWallHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ModifyWallTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ModifyWallRequest> RequestTypeInfo => ContractsJsonContext.Default.ModifyWallRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ModifyWallResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultModifyWallResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ModifyWallRequest> context)
    {
        ValidatedModifyPlan validated = Validate(context.Document.Document, context.Request);

        string summary = validated.Walls.Count == 1
            ? "Modify 1 basic wall."
            : string.Format(CultureInfo.InvariantCulture, "Modify {0} basic walls.", validated.Walls.Count);

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: validated.Walls.Count,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override ModifyWallResult Apply(WriteContext<ModifyWallRequest> context)
    {
        Document document = context.Document.Document;
        ValidatedModifyPlan validated = Validate(document, context.Request);
        ResolvedCoordinateFrame projectFrame = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project);

        List<WallSummary> summaries = context.Transaction("BIMproxy: modify walls", () =>
        {
            foreach (Wall wall in validated.Walls)
            {
                bool changed = ApplyTypeChange(context, validated, wall);
                changed |= ApplyBaseOffset(context, validated, wall);
                changed |= ApplyTopChange(context, validated, wall);
                changed |= ApplyFlip(context, wall);

                if (changed)
                {
                    context.RecordModified(wall);
                }
            }

            document.Regenerate();

            var result = new List<WallSummary>(validated.Walls.Count);
            foreach (Wall wall in validated.Walls)
            {
                result.Add(WallSupport.BuildSummary(document, wall, projectFrame, _text));
            }

            return result;
        });

        return new ModifyWallResult(CoordinateFrames.Project, summaries);
    }

    // 1. Wall type change.
    private static bool ApplyTypeChange(WriteContext<ModifyWallRequest> context, ValidatedModifyPlan validated, Wall wall)
    {
        if (validated.TargetType is not { } targetType || wall.GetTypeId() == targetType.Id)
        {
            return false;
        }

        ElementRef beforeTypeRef = RevitElements.ToRef(wall.WallType);
        context.RecordUndoTypeId(wall);
        try
        {
            // Element.ChangeTypeId: since Revit 2011.
            _ = wall.ChangeTypeId(targetType.Id);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused to change the type of one of the requested walls.",
                "Verify that the target type is compatible with the wall.",
                ex);
        }

        context.RecordChange(
            wall.Id,
            "wallType",
            ParameterData.FromElement(beforeTypeRef),
            ParameterData.FromElement(RevitElements.ToRef(targetType)));
        return true;
    }

    // 2. Base offset change.
    private static bool ApplyBaseOffset(WriteContext<ModifyWallRequest> context, ValidatedModifyPlan validated, Wall wall)
    {
        if (validated.BaseOffsetMetres is not { } newBaseOffsetMetres)
        {
            return false;
        }

        Parameter? baseOffsetParam = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
        if (baseOffsetParam is null || baseOffsetParam.IsReadOnly)
        {
            return false;
        }

        double beforeFeet = baseOffsetParam.AsDouble();
        double afterFeet = WallSupport.MetresToFeet(newBaseOffsetMetres);
        context.RecordUndoParameter(wall, baseOffsetParam, BuiltInParameter.WALL_BASE_OFFSET.ToString(), isTypeParameter: false);
        ParameterWrites.SetParameterOrThrow(baseOffsetParam, afterFeet, "the base offset of the wall");
        context.RecordChange(
            wall.Id,
            BuiltInParameter.WALL_BASE_OFFSET.ToString(),
            ParameterData.FromDouble(WallSupport.FeetToRoundedMetres(beforeFeet)),
            ParameterData.FromDouble(WallSupport.FeetToRoundedMetres(afterFeet)));
        return true;
    }

    // 3. Height / top constraint / top offset changes.
    // Undo operations are recorded so reverse playback restores WALL_HEIGHT_TYPE before the dependent
    // parameter (WALL_TOP_OFFSET or WALL_USER_HEIGHT_PARAM), keeping every parameter writable during undo.
    private static bool ApplyTopChange(WriteContext<ModifyWallRequest> context, ValidatedModifyPlan validated, Wall wall)
    {
        Document document = context.Document.Document;
        if (validated.HeightMetres is { } newHeightMetres)
        {
            ApplyHeight(context, document, wall, newHeightMetres);
            return true;
        }

        if (validated.TopLevel is { } newTopLevel)
        {
            return ApplyTopLevel(context, validated, document, wall, newTopLevel);
        }

        return validated.TopOffsetMetres is { } topOffsetOnlyMetres && ApplyTopOffsetOnly(context, wall, topOffsetOnlyMetres);
    }

    private static void ApplyHeight(WriteContext<ModifyWallRequest> context, Document document, Wall wall, double newHeightMetres)
    {
        Parameter topConstraintParam = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)!;
        Parameter heightParam = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)!;
        Parameter? topOffsetParam = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);

        ElementId beforeTopId = topConstraintParam.AsElementId();
        bool wasTopConstrained = beforeTopId != ElementId.InvalidElementId;
        double beforeHeightFeet = heightParam.AsDouble();
        double afterHeightFeet = WallSupport.MetresToFeet(newHeightMetres);

        if (wasTopConstrained)
        {
            if (topOffsetParam is not null)
            {
                context.RecordUndoParameter(wall, topOffsetParam, BuiltInParameter.WALL_TOP_OFFSET.ToString(), isTypeParameter: false);
            }

            context.RecordUndoParameter(wall, topConstraintParam, BuiltInParameter.WALL_HEIGHT_TYPE.ToString(), isTypeParameter: false);
            ParameterWrites.SetParameterOrThrow(topConstraintParam, ElementId.InvalidElementId, "the top constraint of the wall");

            Element? beforeTopLevel = document.GetElement(beforeTopId);
            context.RecordChange(
                wall.Id,
                BuiltInParameter.WALL_HEIGHT_TYPE.ToString(),
                beforeTopLevel is not null ? ParameterData.FromElement(RevitElements.ToRef(beforeTopLevel)) : null,
                null);
        }
        else
        {
            context.RecordUndoParameter(wall, heightParam, BuiltInParameter.WALL_USER_HEIGHT_PARAM.ToString(), isTypeParameter: false);
        }

        ParameterWrites.SetParameterOrThrow(heightParam, afterHeightFeet, "the height of the wall");
        context.RecordChange(
            wall.Id,
            BuiltInParameter.WALL_USER_HEIGHT_PARAM.ToString(),
            ParameterData.FromDouble(WallSupport.FeetToRoundedMetres(beforeHeightFeet)),
            ParameterData.FromDouble(WallSupport.FeetToRoundedMetres(afterHeightFeet)));
    }

    private static bool ApplyTopLevel(WriteContext<ModifyWallRequest> context, ValidatedModifyPlan validated, Document document, Wall wall, Level newTopLevel)
    {
        bool changed = false;
        Parameter topConstraintParam = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)!;
        Parameter heightParam = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)!;
        Parameter? topOffsetParam = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);

        ElementId beforeTopId = topConstraintParam.AsElementId();
        bool wasTopConstrained = beforeTopId != ElementId.InvalidElementId;
        double? beforeTopOffsetFeet = wasTopConstrained && topOffsetParam is not null ? topOffsetParam.AsDouble() : null;

        if (!wasTopConstrained)
        {
            // Reverse undo order: restore WALL_HEIGHT_TYPE = InvalidElementId first, then WALL_USER_HEIGHT_PARAM.
            context.RecordUndoParameter(wall, heightParam, BuiltInParameter.WALL_USER_HEIGHT_PARAM.ToString(), isTypeParameter: false);
            context.RecordUndoParameter(wall, topConstraintParam, BuiltInParameter.WALL_HEIGHT_TYPE.ToString(), isTypeParameter: false);
        }
        else
        {
            if (validated.TopOffsetMetres is not null && topOffsetParam is not null)
            {
                context.RecordUndoParameter(wall, topOffsetParam, BuiltInParameter.WALL_TOP_OFFSET.ToString(), isTypeParameter: false);
            }

            if (beforeTopId != newTopLevel.Id)
            {
                context.RecordUndoParameter(wall, topConstraintParam, BuiltInParameter.WALL_HEIGHT_TYPE.ToString(), isTypeParameter: false);
            }
        }

        if (beforeTopId != newTopLevel.Id)
        {
            ParameterWrites.SetParameterOrThrow(topConstraintParam, newTopLevel.Id, "the top constraint of the wall");
            Element? beforeTopLevel = wasTopConstrained ? document.GetElement(beforeTopId) : null;
            context.RecordChange(
                wall.Id,
                BuiltInParameter.WALL_HEIGHT_TYPE.ToString(),
                beforeTopLevel is not null ? ParameterData.FromElement(RevitElements.ToRef(beforeTopLevel)) : null,
                ParameterData.FromElement(RevitElements.ToRef(newTopLevel)));
            changed = true;
        }

        if (validated.TopOffsetMetres is { } newTopOffsetMetres && topOffsetParam is not null && !topOffsetParam.IsReadOnly)
        {
            double afterFeet = WallSupport.MetresToFeet(newTopOffsetMetres);
            ParameterWrites.SetParameterOrThrow(topOffsetParam, afterFeet, "the top offset of the wall");
            context.RecordChange(
                wall.Id,
                BuiltInParameter.WALL_TOP_OFFSET.ToString(),
                beforeTopOffsetFeet is { } bt ? ParameterData.FromDouble(WallSupport.FeetToRoundedMetres(bt)) : null,
                ParameterData.FromDouble(WallSupport.FeetToRoundedMetres(afterFeet)));
            changed = true;
        }

        return changed;
    }

    private static bool ApplyTopOffsetOnly(WriteContext<ModifyWallRequest> context, Wall wall, double topOffsetMetres)
    {
        Parameter? topOffsetParam = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
        if (topOffsetParam is null || topOffsetParam.IsReadOnly)
        {
            return false;
        }

        double beforeFeet = topOffsetParam.AsDouble();
        double afterFeet = WallSupport.MetresToFeet(topOffsetMetres);
        context.RecordUndoParameter(wall, topOffsetParam, BuiltInParameter.WALL_TOP_OFFSET.ToString(), isTypeParameter: false);
        ParameterWrites.SetParameterOrThrow(topOffsetParam, afterFeet, "the top offset of the wall");
        context.RecordChange(
            wall.Id,
            BuiltInParameter.WALL_TOP_OFFSET.ToString(),
            ParameterData.FromDouble(WallSupport.FeetToRoundedMetres(beforeFeet)),
            ParameterData.FromDouble(WallSupport.FeetToRoundedMetres(afterFeet)));
        return true;
    }

    // 4. Flip wall orientation.
    private static bool ApplyFlip(WriteContext<ModifyWallRequest> context, Wall wall)
    {
        if (!context.Request.Flip)
        {
            return false;
        }

        bool beforeFlipped = wall.Flipped;
        context.RecordUndoFlipWall(wall);
        // Wall.Flip: pre-2024 API.
        wall.Flip();
        context.RecordChange(
            wall.Id,
            "flipped",
            ParameterData.FromInteger(beforeFlipped ? 1 : 0),
            ParameterData.FromInteger(wall.Flipped ? 1 : 0));
        return true;
    }

    private ValidatedModifyPlan Validate(Document document, ModifyWallRequest request)
    {
        IReadOnlyList<long> ids = WallPathBuilder.ValidateWallIds(request.Ids);

        bool hasAnyModification = request.TypeId is not null
            || request.TypeName is not null
            || request.TopLevelId is not null
            || request.Height is not null
            || request.BaseOffset is not null
            || request.TopOffset is not null
            || request.Flip;

        if (!hasAnyModification)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify at least one modification: 'typeId', 'typeName', 'height', 'topLevelId', 'baseOffset', 'topOffset', or 'flip: true'.",
                "Provide one or more fields to change on the target walls.");
        }

        if (request.TopLevelId is not null && request.Height is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify either 'topLevelId' or 'height', not both.",
                "Use 'topLevelId' for a top-constrained wall, or 'height' (m) for an unconnected wall.");
        }

        if (request.Height is not null && request.TopOffset is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'topOffset' cannot be combined with unconnected 'height'.",
                "Omit 'topOffset' when setting 'height', or pass 'topLevelId' instead of 'height'.");
        }

        WallType? targetType = WallSupport.ResolveBasicWallType(document, _text, request.TypeId, request.TypeName, required: false);
        Level? topLevel = request.TopLevelId is { } topId ? WallSupport.ResolveLevel(document, topId, "topLevelId") : null;
        double? heightMetres = request.Height is { } h ? WallPathBuilder.ValidateHeight(h) : null;
        double? baseOffsetMetres = request.BaseOffset is { } bo ? WallPathBuilder.ValidateOffset(bo, "baseOffset") : null;
        double? topOffsetMetres = request.TopOffset is { } to ? WallPathBuilder.ValidateOffset(to, "topOffset") : null;

        var missing = new List<long>();
        var nonWalls = new List<long>();
        var unsupportedWalls = new List<long>();
        var walls = new List<Wall>(ids.Count);

        foreach (long id in ids)
        {
            Element? element = document.GetElement(new ElementId(id));
            if (element is null)
            {
                missing.Add(id);
                continue;
            }

            if (element is not Wall wall)
            {
                nonWalls.Add(id);
                continue;
            }

            if (wall.WallType.Kind != WallKind.Basic)
            {
                unsupportedWalls.Add(id);
                continue;
            }

            walls.Add(wall);
        }

        if (missing.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "One or more requested wall ids were not found in the document.",
                "Verify wall ids with query_elements or get_element before calling modify_wall.",
                ErrorDetails.Technical(("missingIds", FormatIds(missing))));
        }

        if (nonWalls.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "One or more requested element ids are not walls.",
                "Pass only Wall element ids to modify_wall.",
                ErrorDetails.Technical(("nonWallIds", FormatIds(nonWalls))));
        }

        if (unsupportedWalls.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Curtain walls and non-basic walls are not supported by modify_wall.",
                "Target only Basic walls with modify_wall.",
                ErrorDetails.Technical(("unsupportedWallIds", FormatIds(unsupportedWalls))));
        }

        double toleranceFeet = document.Application.ShortCurveTolerance;
        foreach (Wall wall in walls)
        {
            ElementId baseLevelId = wall.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() ?? wall.LevelId;
            Level? baseLevel = baseLevelId != ElementId.InvalidElementId ? document.GetElement(baseLevelId) as Level : null;
            double currentBaseOffsetFeet = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0.0;
            double effectiveBaseOffsetFeet = baseOffsetMetres is { } newBo ? WallSupport.MetresToFeet(newBo) : currentBaseOffsetFeet;

            ElementId currentTopId = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.AsElementId() ?? ElementId.InvalidElementId;
            Level? effectiveTopLevel = heightMetres is not null
                ? null
                : topLevel ?? (currentTopId != ElementId.InvalidElementId ? document.GetElement(currentTopId) as Level : null);

            if (topOffsetMetres is not null && effectiveTopLevel is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Cannot set 'topOffset' on an unconnected wall.",
                    "Pass 'topLevelId' to constrain the wall top, or adjust unconnected 'height' instead.",
                    ErrorDetails.Technical(("wallId", RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture))));
            }

            if (effectiveTopLevel is not null && baseLevel is not null)
            {
                double currentTopOffsetFeet = currentTopId != ElementId.InvalidElementId
                    ? (wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)?.AsDouble() ?? 0.0)
                    : 0.0;
                double effectiveTopOffsetFeet = topOffsetMetres is { } newTo ? WallSupport.MetresToFeet(newTo) : currentTopOffsetFeet;

                double effectiveBaseFeet = baseLevel.Elevation + effectiveBaseOffsetFeet;
                double effectiveTopFeet = effectiveTopLevel.Elevation + effectiveTopOffsetFeet;
                if (effectiveTopFeet <= effectiveBaseFeet + toleranceFeet)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The resulting top elevation (top level + topOffset) must be strictly above the base elevation (base level + baseOffset).",
                        "Adjust 'topLevelId', 'topOffset', or 'baseOffset' so wall height stays positive.",
                        ErrorDetails.Technical(("wallId", RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture))));
                }
            }
        }

        return new ValidatedModifyPlan(walls, targetType, topLevel, heightMetres, baseOffsetMetres, topOffsetMetres);
    }

    private static string FormatIds(IReadOnlyList<long> ids) =>
        string.Join(", ", ids.Select(static id => id.ToString(CultureInfo.InvariantCulture)));

    private sealed record ValidatedModifyPlan(
        IReadOnlyList<Wall> Walls,
        WallType? TargetType,
        Level? TopLevel,
        double? HeightMetres,
        double? BaseOffsetMetres,
        double? TopOffsetMetres);
}
