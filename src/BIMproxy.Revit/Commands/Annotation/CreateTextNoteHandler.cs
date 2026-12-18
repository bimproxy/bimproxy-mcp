// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>create_text_note</c> (annotation, Write).</summary>
public sealed class CreateTextNoteHandler : RevitWriteHandler<CreateTextNoteRequest, CreateTextNoteResult>
{
    private const int MaxLength = 2000;

    /// <summary>Initializes a new instance.</summary>
    public CreateTextNoteHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnnotationTools.CreateTextNote;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateTextNoteRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateTextNoteRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateTextNoteResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateTextNoteResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateTextNoteRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create a text note.");
    }

    /// <inheritdoc />
    protected override CreateTextNoteResult Apply(WriteContext<CreateTextNoteRequest> context)
    {
        Document document = context.Document.Document;
        (View view, ElementId typeId) = Validate(document, context.Request);
        CreateTextNoteRequest request = context.Request;
        XYZ point = ToPoint(document, view, request.Position);
        XYZ[] leaderEnds = (request.Leaders ?? []).Select(l => ToPoint(document, view, l.End)).ToArray();

        TextNote note = context.Transaction("BIMproxy: create text note", () =>
        {
            try
            {
                var options = new TextNoteOptions(typeId) { Rotation = (request.Rotation ?? 0) * Math.PI / 180 };
                TextNote created = request.Width is > 0 and { } width
                    ? TextNote.Create(document, view.Id, point, Feet(width), request.Text, options)
                    : TextNote.Create(document, view.Id, point, request.Text, options);
                for (int i = 0; i < leaderEnds.Length; i++)
                {
                    Leader leader = created.AddLeader(LeaderType(request.Leaders![i]));
                    leader.End = leaderEnds[i];
                }

                return created;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit cannot place this text note (view, width, or a leader end that coincides with the text).",
                    "Use a plan, section, elevation, drafting view or a sheet, a width of a few centimetres or more, and leader ends away from the text.",
                    ex);
            }
        });

        context.RecordCreated(note);
        return new CreateTextNoteResult(RevitElements.ToRef(note));
    }

    private static (View View, ElementId TypeId) Validate(Document document, CreateTextNoteRequest request)
    {
        if (request.ViewId <= 0 || document.GetElement(new ElementId(request.ViewId)) is not View view || view.IsTemplate || view is View3D or ViewSchedule)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'viewId' must be a plan, section, elevation, drafting view or a sheet.",
                "Call list_views or list_sheets to find the view.");
        }

        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > MaxLength)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'text' must contain 1 to 2000 characters.", "Shorten the text or split it into several notes.");
        }

        if (request.Position is null || double.IsNaN(request.Position.X) || double.IsNaN(request.Position.Y) || double.IsInfinity(request.Position.X) || double.IsInfinity(request.Position.Y))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'position' must be a finite point in metres.", "Pass {\"x\": 5.0, \"y\": 3.0}.");
        }

        ValidateOptions(request);
        ElementId typeId;
        if (request.TypeId is { } id)
        {
            if (document.GetElement(new ElementId(id)) is not TextNoteType type)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a text type.", "Call list_types with category 'OST_TextNotes', or omit 'typeId'.");
            }

            typeId = type.Id;
        }
        else
        {
            typeId = document.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
        }

        return (view, typeId);
    }

    private static void ValidateOptions(CreateTextNoteRequest request)
    {
        if (request.Width is { } width && (IsNotFinite(width) || width < 0 || width > 5))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'width' must be between 0 and 5 metres.", "Pass the width on paper in metres, for example 0.06.");
        }

        if (request.Rotation is { } rotation && IsNotFinite(rotation))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'rotation' must be a finite angle in degrees.", "Pass for example 90.");
        }

        if (request.Leaders is { } leaders)
        {
            if (leaders.Count is < 1 or > 4)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'leaders' holds 1 to 4 leaders.", "Remove 'leaders' for a note without a leader.");
            }

            foreach (TextNoteLeaderSpec leader in leaders)
            {
                if (leader.Side is not ("left" or "right") || leader.Shape is not (null or "straight" or "arc") || leader.End is null
                    || IsNotFinite(leader.End.X) || IsNotFinite(leader.End.Y))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "A leader needs a 'side' (left or right), a 'shape' (straight or arc) and a finite 'end' point.",
                        "For example {\"side\": \"left\", \"end\": [5, 3]}.");
                }
            }
        }
    }

    private static bool IsNotFinite(double value) => double.IsNaN(value) || double.IsInfinity(value);

    private static XYZ ToPoint(Document document, View view, PlanPoint position)
    {
        if (view is ViewSheet)
        {
            return new XYZ(Feet(position.X), Feet(position.Y), 0);
        }

        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        XYZ xy = projectToInternal.OfPoint(new XYZ(Feet(position.X), Feet(position.Y), 0));
        return new XYZ(xy.X, xy.Y, view.GenLevel?.Elevation ?? xy.Z);
    }

    private static TextNoteLeaderTypes LeaderType(TextNoteLeaderSpec leader)
    {
        bool arc = leader.Shape == "arc";
        return leader.Side == "left"
            ? (arc ? TextNoteLeaderTypes.TNLT_ARC_L : TextNoteLeaderTypes.TNLT_STRAIGHT_L)
            : (arc ? TextNoteLeaderTypes.TNLT_ARC_R : TextNoteLeaderTypes.TNLT_STRAIGHT_R);
    }

    private static double Feet(double metres) => RevitUnits.ToFeet(metres);
}
