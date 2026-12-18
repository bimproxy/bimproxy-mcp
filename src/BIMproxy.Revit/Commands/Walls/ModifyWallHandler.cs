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
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>
/// <c>modify_wall</c> (core, Write): modifies 1 to 500 existing basic walls (type, height/top level, base/top offsets, flip) in
/// one atomic transaction, recording inverse undo operations and before/after changes.
/// </summary>
public sealed class ModifyWallHandler : RevitWriteHandler<ModifyWallRequest, ModifyWallResult>
{
    private const double BodyToleranceMetres = 0.001;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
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
            ? "Modify 1 wall."
            : string.Format(CultureInfo.InvariantCulture, "Modify {0} walls.", validated.Walls.Count);

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: validated.Walls.Count,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary,
            OwnModifyCount: context.CountOwn(validated.Walls.Select(static wall => RevitElements.ToInt64(wall.Id))));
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
                changed |= ApplyLocationLine(context, validated, wall);
                changed |= ApplyBaseOffset(context, validated, wall);
                changed |= ApplyTopChange(context, validated, wall);
                changed |= ApplyFlip(context, wall);
                changed |= ApplyAttachments(context, validated, wall);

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

    // Wall type change.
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

    // Base offset change.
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

    // Undo operations are recorded so reverse playback restores WALL_HEIGHT_TYPE before the dependent parameter
    // (WALL_TOP_OFFSET or WALL_USER_HEIGHT_PARAM), keeping every parameter writable during undo.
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

    // Flip wall orientation.
    private static bool ApplyFlip(WriteContext<ModifyWallRequest> context, Wall wall)
    {
        if (!context.Request.Flip)
        {
            return false;
        }

        bool beforeFlipped = wall.Flipped;
        context.RecordUndoFlipWall(wall);
        wall.Flip();
        context.RecordChange(
            wall.Id,
            "flipped",
            ParameterData.FromInteger(beforeFlipped ? 1 : 0),
            ParameterData.FromInteger(wall.Flipped ? 1 : 0));
        return true;
    }

    // Location line. Revit keeps the body centred on the location curve whatever the location line says, so BIMproxy does the offset
    // itself from the compound structure: by default the body stays and only the line changes (the curve is the centre of the body);
    // with keepLocationCurve the line the user drew stays where it was and the wall moves by the difference of the two offsets.
    // What Revit holds after the write is read back from the body: a face more than a millimetre away is a warning.
    private bool ApplyLocationLine(WriteContext<ModifyWallRequest> context, ValidatedModifyPlan validated, Wall wall)
    {
        if (validated.LocationLine is not { } target)
        {
            return false;
        }

        Document document = wall.Document;
        Parameter parameter = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)!;
        int before = parameter.AsInteger();
        if (before == (int)target)
        {
            return false;
        }

        document.Regenerate();
        // A copy: the curve Revit hands out is invalid once the wall's curve has been set.
        Curve original = WallPlacementSupport.ReadSupportedCurve(wall)!.Clone();
        (double Min, double Max)? bodyBefore = WallPlacementSupport.BodyRange(wall, original);
        double toleranceFeet = WallSupport.MetresToFeet(BodyToleranceMetres);

        double offsetBefore = WallPlacementSupport.FaceOffsetFeet(wall.WallType, (WallLocationLine)before);
        double offsetAfter = WallPlacementSupport.FaceOffsetFeet(wall.WallType, target);
        int sign = WallPlacementSupport.ExteriorSign(wall, original);

        // Undone in reverse: the parameter first, then the curve.
        context.RecordUndoOperation(WallPlacementSupport.CaptureCurve(wall, original));
        context.RecordUndoParameter(wall, parameter, BuiltInParameter.WALL_KEY_REF_PARAM.ToString(), isTypeParameter: false);
        ParameterWrites.SetParameterOrThrow(parameter, (int)target, "the location line of the wall");
        document.Regenerate();

        // The line the user drew stays: the centre moves by the difference of the offsets, towards the exterior.
        double centreShift = (offsetBefore - offsetAfter) * sign;
        Curve? wanted = null;
        if (context.Request.KeepLocationCurve && Math.Abs(centreShift) > 1e-9)
        {
            wanted = WallPlacementSupport.Shifted(original, centreShift, document.Application.ShortCurveTolerance)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "With this location line the curve of an arc wall would have no radius left.",
                    "Pick a location line on the other side of the wall, or a larger radius.",
                    ErrorDetails.Technical(("wallId", RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture))));
        }

        if (wanted is not null && wall.Location is LocationCurve locationCurve)
        {
            locationCurve.Curve = wanted;
            document.Regenerate();
        }

        VerifyLocationLine(context, wall, target, original, bodyBefore, wanted is null ? 0.0 : centreShift, toleranceFeet);
        context.RecordChange(
            wall.Id,
            "locationLine",
            ParameterData.FromText(_text.Create(WallSupport.FromRevitLocationLine((WallLocationLine)before), DataClass.Technical)),
            ParameterData.FromText(_text.Create(WallSupport.FromRevitLocationLine(target), DataClass.Technical)));
        return true;
    }

    // What Revit holds after the write, not what was asked: a value it did not keep is a warning.
    private static void VerifyLocationLine(
        WriteContext<ModifyWallRequest> context,
        Wall wall,
        WallLocationLine target,
        Curve original,
        (double Min, double Max)? bodyBefore,
        double expectedShift,
        double toleranceFeet)
    {
        string id = RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture);
        if (wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsInteger() != (int)target)
        {
            context.Warn("value_not_applied", "Revit did not keep the location line of wall " + id + ".");
            return;
        }

        if (bodyBefore is { } was && WallPlacementSupport.BodyRange(wall, original) is { } now)
        {
            double moved = ((now.Min + now.Max) / 2.0) - ((was.Min + was.Max) / 2.0);
            if (Math.Abs(moved - expectedShift) > toleranceFeet)
            {
                context.Warn(
                    "value_not_applied",
                    "The body of wall " + id + " moved by " + (moved * 304.8).ToString("0.#", CultureInfo.InvariantCulture) + " mm when its location line changed, not by " + (expectedShift * 304.8).ToString("0.#", CultureInfo.InvariantCulture) + " mm.");
            }
        }
    }

    // Detach first, then attach, so one call can swap a target. What Revit kept is read back.
    private static bool ApplyAttachments(WriteContext<ModifyWallRequest> context, ValidatedModifyPlan validated, Wall wall)
    {
        if (validated.Detach is null && validated.AttachTop.Count == 0 && validated.AttachBase.Count == 0)
        {
            return false;
        }

        Document document = wall.Document;
        bool changed = false;
        ModelText beforeTop = AttachmentText(wall, top: true);
        ModelText beforeBase = AttachmentText(wall, top: false);
        foreach (bool top in new[] { true, false })
        {
            IReadOnlyList<Element> attach = top ? validated.AttachTop : validated.AttachBase;
            IReadOnlyList<long> current = WallAttachmentCompatibility.GetIds(wall, top);
            List<long> removals = validated.Detach is null
                ? []
                : validated.Detach.All ? current.ToList() : validated.Detach.Ids.Where(current.Contains).ToList();
            var additions = attach.Where(target => !current.Contains(RevitElements.ToInt64(target.Id)) || removals.Contains(RevitElements.ToInt64(target.Id))).ToList();
            if (removals.Count == 0 && additions.Count == 0)
            {
                continue;
            }

            context.RecordUndoOperation(WallPlacementSupport.CaptureAttachments(wall, top));
            foreach (long id in removals)
            {
                WallAttachmentCompatibility.Remove(wall, new ElementId(id), top);
            }

            foreach (Element target in additions)
            {
                try
                {
                    WallAttachmentCompatibility.Add(wall, target.Id, top);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused to attach wall " + RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture)
                            + " to element " + RevitElements.ToInt64(target.Id).ToString(CultureInfo.InvariantCulture) + ".",
                        "Pick a roof, floor, ceiling or toposolid the wall can reach.",
                        ex);
                }
            }

            changed = true;
        }

        if (!changed)
        {
            WarnNothingDetached(context, validated, wall);
            return false;
        }

        document.Regenerate();
        foreach (bool top in new[] { true, false })
        {
            IReadOnlyList<Element> attach = top ? validated.AttachTop : validated.AttachBase;
            IReadOnlyList<long> kept = WallAttachmentCompatibility.GetIds(wall, top);
            string end = top ? "top" : "base";
            string id = RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture);
            foreach (Element target in attach.Where(target => !kept.Contains(RevitElements.ToInt64(target.Id))))
            {
                context.Warn(
                    "value_not_applied",
                    "Revit did not keep the " + end + " attachment of wall " + id + " to element " + RevitElements.ToInt64(target.Id).ToString(CultureInfo.InvariantCulture) + ".");
            }

            if (validated.Detach is { } detach)
            {
                long[] stillThere = (detach.All ? kept : kept.Where(detach.Ids.Contains).ToList()).Where(k => !attach.Any(a => RevitElements.ToInt64(a.Id) == k)).ToArray();
                if (stillThere.Length > 0)
                {
                    context.Warn(
                        "value_not_applied",
                        "Revit kept the " + end + " attachment of wall " + id + " to " + string.Join(", ", stillThere.Select(static v => v.ToString(CultureInfo.InvariantCulture))) + ".");
                }
            }
        }

        context.RecordChange(wall.Id, "attachTop", ParameterData.FromText(beforeTop), ParameterData.FromText(AttachmentText(wall, top: true)));
        context.RecordChange(wall.Id, "attachBase", ParameterData.FromText(beforeBase), ParameterData.FromText(AttachmentText(wall, top: false)));
        return true;
    }

    // An id asked to detach that the wall was not attached to is told, not an error.
    private static void WarnNothingDetached(WriteContext<ModifyWallRequest> context, ValidatedModifyPlan validated, Wall wall)
    {
        if (validated.Detach is { All: false } detach)
        {
            context.Warn(
                "not_attached",
                "Wall " + RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture) + " is not attached to " + string.Join(", ", detach.Ids.Select(static v => v.ToString(CultureInfo.InvariantCulture))) + ".");
        }
    }

    private static ModelText AttachmentText(Wall wall, bool top) =>
        new(string.Join(",", WallAttachmentCompatibility.GetIds(wall, top).Select(static v => v.ToString(CultureInfo.InvariantCulture))), false, DataClass.Technical);

    private ValidatedModifyPlan Validate(Document document, ModifyWallRequest request)
    {
        IReadOnlyList<long> ids = WallPathBuilder.ValidateWallIds(request.Ids);

        bool hasAnyModification = request.TypeId is not null
            || request.TypeName is not null
            || request.TopLevelId is not null
            || request.Height is not null
            || request.BaseOffset is not null
            || request.TopOffset is not null
            || request.Flip
            || request.LocationLine is not null
            || request.AttachTop is not null
            || request.AttachBase is not null
            || request.Detach is not null;

        if (!hasAnyModification)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify at least one modification: 'typeId', 'typeName', 'height', 'topLevelId', 'baseOffset', 'topOffset', 'locationLine', 'attachTop', 'attachBase', 'detach', or 'flip: true'.",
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
        WallLocationLine? locationLine = request.LocationLine is null
            ? null
            : WallSupport.ToRevitLocationLine(WallPathBuilder.ParseLocationLine(request.LocationLine));

        if (request.KeepLocationCurve && locationLine is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'keepLocationCurve' needs 'locationLine'.",
                "Pass 'locationLine' with 'keepLocationCurve', or leave it out.");
        }

        if (request.AttachTop is not null || request.AttachBase is not null || request.Detach is not null)
        {
            WallAttachmentCompatibility.EnsureSupported();
        }

        IReadOnlyList<Element> attachTop = ResolveAttachTargets(document, request.AttachTop, "attachTop");
        IReadOnlyList<Element> attachBase = ResolveAttachTargets(document, request.AttachBase, "attachBase");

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

            if (wall.WallType.Kind is not (WallKind.Basic or WallKind.Curtain))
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
                "Stacked and other special walls are not supported by modify_wall.",
                "Target only basic or curtain walls with modify_wall.",
                ErrorDetails.Technical(("unsupportedWallIds", FormatIds(unsupportedWalls))));
        }

        RefuseWhatCurtainWallsCannot(walls, targetType, locationLine);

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

        return new ValidatedModifyPlan(
            walls,
            targetType,
            topLevel,
            heightMetres,
            baseOffsetMetres,
            topOffsetMetres,
            locationLine,
            attachTop,
            attachBase,
            request.Detach);
    }

    // A curtain wall takes no new type (the grid and panels belong to its type) and has no core to put a location line on.
    private static void RefuseWhatCurtainWallsCannot(IReadOnlyList<Wall> walls, WallType? targetType, WallLocationLine? locationLine)
    {
        List<long> curtain = walls.Where(static wall => wall.WallType.Kind == WallKind.Curtain).Select(static wall => RevitElements.ToInt64(wall.Id)).ToList();
        if (curtain.Count > 0 && (targetType is not null || locationLine is not null))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The type and the location line of a curtain wall cannot be changed here.",
                "Curtain walls accept flip, height, topLevelId, baseOffset, topOffset, attachTop, attachBase and detach.",
                ErrorDetails.Technical(("curtainWallIds", FormatIds(curtain))));
        }

        if (locationLine is null)
        {
            return;
        }

        List<long> unsupported = walls.Where(static wall => WallPlacementSupport.ReadSupportedCurve(wall) is null).Select(static wall => RevitElements.ToInt64(wall.Id)).ToList();
        if (unsupported.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The location line can be changed on straight and arc walls only.",
                "Leave these walls out of the call.",
                ErrorDetails.Technical(("wallIds", FormatIds(unsupported))));
        }
    }

    // Roofs, floors, ceilings and toposolids Revit accepts as a target, each refused by its id when it is not one.
    private static List<Element> ResolveAttachTargets(Document document, IReadOnlyList<long>? ids, string argument)
    {
        if (ids is null)
        {
            return [];
        }

        if (ids.Count is < 1 or > WallDetach.MaxIds || ids.Distinct().Count() != ids.Count)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' takes 1 to " + WallDetach.MaxIds + " distinct element ids.",
                "Pass the ids of the roofs, floors, ceilings or toposolids to attach to.");
        }

        var targets = new List<Element>(ids.Count);
        var refused = new List<long>();
        foreach (long id in ids)
        {
            Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
            if (element is not null && IsAttachTarget(element) && WallAttachmentCompatibility.IsValidTarget(document, element.Id))
            {
                targets.Add(element);
            }
            else
            {
                refused.Add(id);
            }
        }

        if (refused.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A wall can be attached only to a roof, a floor, a ceiling or a toposolid: Revit does not accept some of the ids of '" + argument + "'.",
                "Find the target with query_elements (categories OST_Roofs, OST_Floors, OST_Ceilings, OST_Toposolid).",
                ErrorDetails.Technical(("refusedIds", FormatIds(refused))));
        }

        return targets;
    }

    private static bool IsAttachTarget(Element element) =>
        element is RoofBase or Floor or Ceiling
        || element.Category?.BuiltInCategory == BuiltInCategory.OST_Toposolid;

    private static string FormatIds(IReadOnlyList<long> ids) =>
        string.Join(", ", ids.Select(static id => id.ToString(CultureInfo.InvariantCulture)));

    private sealed record ValidatedModifyPlan(
        IReadOnlyList<Wall> Walls,
        WallType? TargetType,
        Level? TopLevel,
        double? HeightMetres,
        double? BaseOffsetMetres,
        double? TopOffsetMetres,
        WallLocationLine? LocationLine,
        IReadOnlyList<Element> AttachTop,
        IReadOnlyList<Element> AttachBase,
        WallDetach? Detach);
}
