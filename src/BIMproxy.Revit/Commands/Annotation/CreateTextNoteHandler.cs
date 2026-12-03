// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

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
    /// <param name="services">Shared handler services.</param>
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
        PlanPoint position = context.Request.Position;
        XYZ point;
        if (view is ViewSheet)
        {
            point = new XYZ(Feet(position.X), Feet(position.Y), 0);
        }
        else
        {
            Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
            XYZ xy = projectToInternal.OfPoint(new XYZ(Feet(position.X), Feet(position.Y), 0));
            double z = view.GenLevel?.Elevation ?? xy.Z;
            point = new XYZ(xy.X, xy.Y, z);
        }

        TextNote note = context.Transaction("BIMproxy: create text note", () =>
        {
            try
            {
                // TextNote.Create (type id overload): since Revit 2016.
                return TextNote.Create(document, view.Id, point, context.Request.Text, typeId);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit cannot place a text note in this view.",
                    "Use a plan, section, elevation, drafting view or a sheet.",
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
            // Document.GetDefaultElementTypeId: since Revit 2014.
            typeId = document.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
        }

        return (view, typeId);
    }

    private static double Feet(double metres) => RevitUnits.ToFeet(metres);
}
