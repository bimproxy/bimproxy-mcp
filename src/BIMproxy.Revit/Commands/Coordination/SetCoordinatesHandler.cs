// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Coordination;

/// <summary>
/// <c>set_coordinates</c> (coordination, Write): moves the project base point or the survey point, sets the angle to true north,
/// acquires the coordinates of a link or publishes them to a link. Moves and true north are undone through the undo record;
/// acquiring and publishing are transactional in Revit only (Ctrl+Z). A dry run changes nothing for the link operations and is
/// rolled back for the others.
/// </summary>
public sealed class SetCoordinatesHandler : RevitWriteHandler<SetCoordinatesRequest, SetCoordinatesResult>
{
    private const double EpsilonFeet = 1e-9;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public SetCoordinatesHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CoordinationTools.SetCoordinates;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetCoordinatesRequest> RequestTypeInfo => ContractsJsonContext.Default.SetCoordinatesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<SetCoordinatesResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultSetCoordinatesResult;

    /// <inheritdoc />
    protected override RiskLevel DeclaredRiskHook(WriteContext<SetCoordinatesRequest> context, WritePlan plan) =>
        // Publishing changes another file of the user (once they save it): with approval mode on, the user decides, as for an overwrite.
        RiskForFileOverwrite(context.Request.Operation == CoordinateOperations.PublishToLink);

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<SetCoordinatesRequest> context, WriteChangeSnapshot changes)
    {
        if (context.IsDryRun)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun);
        }

        return context.Request.Operation is CoordinateOperations.AcquireFromLink or CoordinateOperations.PublishToLink
            ? UndoAvailability.Unavailable("coordinates acquired or published are restored with Ctrl+Z in Revit")
            : base.BuildUndoHook(context, changes);
    }

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<SetCoordinatesRequest> context)
    {
        Prepared prepared = Prepare(context);
        return prepared.Args.Operation switch
        {
            CoordinateOperations.MoveBasePoint => new WritePlan(0, 1, 0, DeletedElementKinds.None, "Move the project base point."),
            CoordinateOperations.MoveSurveyPoint => new WritePlan(0, 1, 0, DeletedElementKinds.None, "Move the survey point."),
            CoordinateOperations.SetTrueNorth => new WritePlan(0, 1, 0, DeletedElementKinds.None, "Set the angle to true north."),
            CoordinateOperations.AcquireFromLink => new WritePlan(0, 1, 0, DeletedElementKinds.None, "Acquire the shared coordinates of a link."),
            _ => new WritePlan(0, 0, 0, DeletedElementKinds.None, "Publish the shared coordinates to a link (the link must be saved in Revit).", AlwaysConfirm: true),
        };
    }

    /// <inheritdoc />
    protected override SetCoordinatesResult Apply(WriteContext<SetCoordinatesRequest> context)
    {
        Prepared prepared = Prepare(context);
        Document document = context.Document.Document;
        SetCoordinatesPlan args = prepared.Args;
        switch (args.Operation)
        {
            case CoordinateOperations.MoveBasePoint:
            case CoordinateOperations.MoveSurveyPoint:
                Move(context, prepared);
                break;

            case CoordinateOperations.SetTrueNorth:
                SetTrueNorth(context, prepared);
                break;

            case CoordinateOperations.AcquireFromLink:
                if (context.IsDryRun)
                {
                    return new SetCoordinatesResult(args.Operation, null, null, null);
                }

                Acquire(context, prepared);
                break;

            default:
                if (context.IsDryRun)
                {
                    return new SetCoordinatesResult(args.Operation, null, null, null);
                }

                Publish(context, prepared);
                break;
        }

        bool withhold = CoordinationSupport.Withholds(context.Egress.Level);
        if (withhold)
        {
            CoordinationSupport.WarnWithheld(context.Warn);
        }

        return new SetCoordinatesResult(
            args.Operation,
            CoordinationSupport.ReadPoint(CoordinationSupport.ProjectBasePoint(document), withhold),
            CoordinationSupport.ReadPoint(CoordinationSupport.SurveyPoint(document), withhold),
            CoordinationSupport.AngleToTrueNorth(document));
    }

    private static void SetPoint(WriteContext<SetCoordinatesRequest> context, BasePoint point, BuiltInParameter id, double metres, string field)
    {
        Parameter? parameter = point.get_Parameter(id);
        if (parameter is null || parameter.IsReadOnly)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This coordinate cannot be edited on this point.",
                "A clipped survey point has read-only shared coordinates: use 'position' to move it, or unclip it in Revit.");
        }

        double before = parameter.AsDouble();
        double after = CoordinationSupport.Feet(metres);
        if (Math.Abs(before - after) < EpsilonFeet)
        {
            return;
        }

        context.RecordUndoParameter(point, parameter, id.ToString(), isTypeParameter: false);
        if (!parameter.Set(after))
        {
            throw new BimproxyException(ErrorCodes.RevitFailure, "Revit refused this coordinate.", "Check the value, then retry.");
        }

        context.RecordModified(point);

        // The before and after values of a shared coordinate are real-world coordinates: not echoed below the Open level.
        if (!CoordinationSupport.Withholds(context.Egress.Level))
        {
            context.RecordChange(point.Id, field, ParameterData.FromDouble(CoordinationSupport.Metres(before)), ParameterData.FromDouble(CoordinationSupport.Metres(after)));
        }
    }

    private static void Move(WriteContext<SetCoordinatesRequest> context, Prepared prepared)
    {
        BasePoint point = prepared.Point!;
        SetCoordinatesPlan args = prepared.Args;
        context.Transaction("BIMproxy: move " + (point.IsShared ? "survey point" : "project base point"), () =>
        {
            if (args.Mode == BasePointMoveMode.Shared)
            {
                if (args.EastWest is { } ew)
                {
                    SetPoint(context, point, BuiltInParameter.BASEPOINT_EASTWEST_PARAM, ew, "eastWest");
                }

                if (args.NorthSouth is { } ns)
                {
                    SetPoint(context, point, BuiltInParameter.BASEPOINT_NORTHSOUTH_PARAM, ns, "northSouth");
                }

                if (args.Elevation is { } elevation)
                {
                    SetPoint(context, point, BuiltInParameter.BASEPOINT_ELEVATION_PARAM, elevation, "elevation");
                }

                return;
            }

            XYZ before = point.Position;
            IReadOnlyList<double> target = args.Position!;
            var after = new XYZ(CoordinationSupport.Feet(target[0]), CoordinationSupport.Feet(target[1]), target.Count > 2 ? CoordinationSupport.Feet(target[2]) : before.Z);
            XYZ delta = after - before;
            if (delta.GetLength() < EpsilonFeet)
            {
                return;
            }

            foreach (UndoOperation operation in ElementTransformSupport.UndoOperations([point], "move", delta.Negate(), null, null))
            {
                context.RecordUndoOperation(operation);
            }

            // ElementTransformUtils.MoveElement: since Revit 2012 (a base point moves like any element).
            ElementTransformUtils.MoveElement(context.Document.Document, point.Id, delta);
            context.RecordModified(point);

            // The internal position of the survey point is the offset of the site: not echoed below the Open level.
            if (point.IsShared && CoordinationSupport.Withholds(context.Egress.Level))
            {
                return;
            }

            XYZ now = point.Position;
            context.RecordChange(point.Id, "position.x", ParameterData.FromDouble(CoordinationSupport.Metres(before.X)), ParameterData.FromDouble(CoordinationSupport.Metres(now.X)));
            context.RecordChange(point.Id, "position.y", ParameterData.FromDouble(CoordinationSupport.Metres(before.Y)), ParameterData.FromDouble(CoordinationSupport.Metres(now.Y)));
            context.RecordChange(point.Id, "position.z", ParameterData.FromDouble(CoordinationSupport.Metres(before.Z)), ParameterData.FromDouble(CoordinationSupport.Metres(now.Z)));
        });
    }

    private static void SetTrueNorth(WriteContext<SetCoordinatesRequest> context, Prepared prepared)
    {
        BasePoint point = prepared.Point!;
        context.Transaction("BIMproxy: set true north", () =>
        {
            Parameter parameter = point.get_Parameter(BuiltInParameter.BASEPOINT_ANGLETON_PARAM)!;
            double before = parameter.AsDouble();
            double after = UnitUtils.ConvertToInternalUnits(prepared.Args.AngleDegrees!.Value, UnitTypeId.Degrees);
            if (Math.Abs(before - after) < EpsilonFeet)
            {
                return;
            }

            context.RecordUndoParameter(point, parameter, nameof(BuiltInParameter.BASEPOINT_ANGLETON_PARAM), isTypeParameter: false);
            if (!parameter.Set(after))
            {
                throw new BimproxyException(ErrorCodes.RevitFailure, "Revit refused this angle.", "Check the value, then retry.");
            }

            context.RecordModified(point);
            context.RecordChange(
                point.Id,
                "angleToTrueNorth",
                ParameterData.FromDouble(UnitUtils.ConvertFromInternalUnits(before, UnitTypeId.Degrees)),
                ParameterData.FromDouble(UnitUtils.ConvertFromInternalUnits(after, UnitTypeId.Degrees)));
        });
    }

    private static void Acquire(WriteContext<SetCoordinatesRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        context.Transaction("BIMproxy: acquire coordinates", () =>
        {
            try
            {
                // Document.AcquireCoordinates(ElementId): since Revit 2018.
                document.AcquireCoordinates(prepared.Link!.Id);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused to acquire the coordinates.",
                    "The link must be placed once, and its coordinates must differ from the host's.",
                    ex);
            }

            context.RecordModified(prepared.Link!);
        });
        context.Warn("not_undoable", "Acquired coordinates are restored with Ctrl+Z in Revit.");
    }

    private static void Publish(WriteContext<SetCoordinatesRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        RevitLinkInstance link = prepared.Link!;
        Document linked = link.GetLinkDocument()!;
        context.Transaction("BIMproxy: publish coordinates", () =>
        {
            try
            {
                // Document.PublishCoordinates(LinkElementId): since Revit 2018; the location is the active one of the link.
                document.PublishCoordinates(new LinkElementId(link.Id, linked.ActiveProjectLocation.Id));
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused to publish the coordinates.",
                    "The link must be loaded, editable and placed once.",
                    ex);
            }

            context.RecordModified(link);
        });
        context.Warn("link_not_saved", "The linked file changed in memory only: the user must save that link in Revit to keep the published coordinates. Ctrl+Z in Revit restores them.");
    }

    private static Prepared Prepare(WriteContext<SetCoordinatesRequest> context)
    {
        Document document = context.Document.Document;
        SetCoordinatesPlan args = CoordinationRules.CheckSetCoordinates(context.Request);
        switch (args.Operation)
        {
            case CoordinateOperations.MoveBasePoint:
            case CoordinateOperations.MoveSurveyPoint:
                BasePoint point = args.Operation == CoordinateOperations.MoveBasePoint
                    ? CoordinationSupport.ProjectBasePoint(document)
                    : CoordinationSupport.SurveyPoint(document);
                if (point.Pinned)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The point is pinned.",
                        "Unpin it first with modify_elements (operation 'unpin') on element " + RevitElements.ToInt64(point.Id).ToString(CultureInfo.InvariantCulture) + ".");
                }

                return new Prepared(args, point, null);

            case CoordinateOperations.SetTrueNorth:
                BasePoint northPoint = CoordinationSupport.ProjectBasePoint(document);
                Parameter? angle = northPoint.get_Parameter(BuiltInParameter.BASEPOINT_ANGLETON_PARAM);
                if (angle is null || angle.IsReadOnly)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The angle to true north cannot be edited.",
                        "Check that the project base point is not pinned and that the document is editable.");
                }

                return new Prepared(args, northPoint, null);

            default:
                RevitLinkInstance link = document.GetElement(new ElementId(args.LinkInstanceId!.Value)) as RevitLinkInstance
                    ?? throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "'linkInstanceId' is not a Revit link instance.",
                        "Use the 'instance' id of a Revit link from list_links.");
                if (link.GetLinkDocument() is null)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "The link is not loaded.", "Reload the link with manage_links first.");
                }

                return new Prepared(args, null, link);
        }
    }

    private sealed record Prepared(SetCoordinatesPlan Args, BasePoint? Point, RevitLinkInstance? Link);
}
