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
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>edit_slab_shape</c> (architecture, Write): points and creases of floors, roofs and toposolids.</summary>
public sealed class EditSlabShapeHandler : RevitWriteHandler<EditSlabShapeRequest, EditSlabShapeResult>
{
    private const double MaxOffsetMetres = 1000;

    /// <summary>Initializes a new instance.</summary>
    public EditSlabShapeHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SlabShapeTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<EditSlabShapeRequest> RequestTypeInfo => ContractsJsonContext.Default.EditSlabShapeRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<EditSlabShapeResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultEditSlabShapeResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<EditSlabShapeRequest> context)
    {
        EditSlabShapeRequest request = context.Request;
        Element element = Resolve(context.Document.Document, request.Id);
        CheckArguments(request);
        if (request.Operation == SlabShapeOperations.List)
        {
            return new WritePlan(0, 0, 0, DeletedElementKinds.None, "Read the shape.");
        }

        return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Change the shape of 1 element.", OwnModifyCount: context.CountOwn([RevitElements.ToInt64(element.Id)]));
    }

    /// <inheritdoc />
    protected override EditSlabShapeResult Apply(WriteContext<EditSlabShapeRequest> context)
    {
        Document document = context.Document.Document;
        EditSlabShapeRequest request = context.Request;
        Element element = Resolve(document, request.Id);
        CheckArguments(request);
        SlabShapeEditor editor = EditorOf(element);
        Transform toProject = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame;

        if (request.Operation == SlabShapeOperations.List || context.IsDryRun)
        {
            return Read(element, editor, toProject);
        }

        context.EnsureEditable(element);
        context.RecordUndoOperation(SlabShapeSupport.Capture(element, editor));
        context.Transaction("BIMproxy: edit slab shape", () =>
        {
            try
            {
                Run(document, request, element, editor, toProject);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused this change of the shape. " + RevitMessage.Of(ex),
                    "Check the points are inside the outline and the indices come from a fresh 'list'; floors with a slope arrow cannot be shaped.",
                    ex);
            }
        });

        context.RecordModified(element);
        return Read(element, EditorOf(element), toProject);
    }

    private static void Run(Document document, EditSlabShapeRequest request, Element element, SlabShapeEditor editor, Transform toProject)
    {
        if (request.Operation == SlabShapeOperations.Reset)
        {
            if (editor.IsEnabled)
            {
                editor.ResetSlabShape();
            }

            return;
        }

        if (!editor.IsEnabled)
        {
            editor.Enable();
            document.Regenerate();
        }

        IReadOnlyList<SlabShapeVertex> vertices = Vertices(editor);
        switch (request.Operation)
        {
            case SlabShapeOperations.AddPoints:
                XYZ surface = element.get_BoundingBox(null)?.Max ?? XYZ.Zero;
                Transform fromProject = toProject.Inverse;
                foreach (IReadOnlyList<double> point in request.Points!)
                {
                    XYZ at = fromProject.OfPoint(new XYZ(UnitUtils.ConvertToInternalUnits(point[0], UnitTypeId.Meters), UnitUtils.ConvertToInternalUnits(point[1], UnitTypeId.Meters), 0));
                    SlabShapeVertex created = SlabShapeCompatibility.AddPoint(editor, new XYZ(at.X, at.Y, surface.Z))
                        ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit added no point there.", "Pass points inside the outline of the element.");
                    if (point.Count == 3 && Math.Abs(point[2]) > 1e-9)
                    {
                        editor.ModifySubElement(created, UnitUtils.ConvertToInternalUnits(point[2], UnitTypeId.Meters));
                    }
                }

                break;

            case SlabShapeOperations.SetOffsets:
                foreach (SlabShapeOffset item in request.Vertices ?? [])
                {
                    editor.ModifySubElement(At(vertices, item.Index, "vertices"), UnitUtils.ConvertToInternalUnits(item.Offset, UnitTypeId.Meters));
                }

                IReadOnlyList<SlabShapeCrease> creases = Creases(editor);
                foreach (SlabShapeOffset item in request.Creases ?? [])
                {
                    editor.ModifySubElement(At(creases, item.Index, "creases"), UnitUtils.ConvertToInternalUnits(item.Offset, UnitTypeId.Meters));
                }

                break;

            case SlabShapeOperations.AddSplitLine:
                SlabShapeCompatibility.AddSplitLine(editor, At(vertices, request.From!.Value, "from"), At(vertices, request.To!.Value, "to"));
                break;

            case SlabShapeOperations.DeletePoints:
                // Every index is checked first. Then the highest goes first and the list is read again after each delete, so a
                // vertex object read before an earlier delete is never used and the lower indices keep their meaning.
                List<int> indices = request.Indices!.Distinct().OrderByDescending(static i => i).ToList();
                indices.ForEach(i => _ = At(vertices, i, "indices"));
                foreach (int index in indices)
                {
                    if (!editor.DeletePoint(At(Vertices(editor), index, "indices")))
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "A point cannot be deleted: corners stay.", "Delete interior or edge points; 'reset' removes all.");
                    }
                }

                break;
        }
    }

    private static EditSlabShapeResult Read(Element element, SlabShapeEditor editor, Transform toProject)
    {
        if (!editor.IsEnabled)
        {
            return new EditSlabShapeResult(RevitElements.ToRef(element), false, [], []);
        }

        List<SlabShapePoint> points = Vertices(editor)
            .Select((v, i) => new SlabShapePoint(i, Metres(toProject, v.Position), v.VertexType.ToString().ToLowerInvariant()))
            .ToList();
        List<SlabShapeCreaseInfo> creases = Creases(editor)
            .Select((c, i) => new SlabShapeCreaseInfo(i, Metres(toProject, c.Curve.GetEndPoint(0)), Metres(toProject, c.Curve.GetEndPoint(1)), c.CreaseType.ToString().ToLowerInvariant()))
            .ToList();
        return new EditSlabShapeResult(RevitElements.ToRef(element), true, points, creases);
    }

    private static double[] Metres(Transform toProject, XYZ point)
    {
        XYZ p = toProject.OfPoint(point);
        return
        [
            Math.Round(UnitUtils.ConvertFromInternalUnits(p.X, UnitTypeId.Meters), 3),
            Math.Round(UnitUtils.ConvertFromInternalUnits(p.Y, UnitTypeId.Meters), 3),
            Math.Round(UnitUtils.ConvertFromInternalUnits(p.Z, UnitTypeId.Meters), 3),
        ];
    }

    private static List<SlabShapeVertex> Vertices(SlabShapeEditor editor) => editor.SlabShapeVertices.Cast<SlabShapeVertex>().ToList();

    private static List<SlabShapeCrease> Creases(SlabShapeEditor editor) => editor.SlabShapeCreases.Cast<SlabShapeCrease>().ToList();

    private static T At<T>(IReadOnlyList<T> list, int index, string name) =>
        index >= 0 && index < list.Count
            ? list[index]
            : throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "An index of '{0}' is outside the list ({1} entries).", name, list.Count),
                "Call 'list' first and use its indices.");

    private static SlabShapeEditor EditorOf(Element element) =>
        SlabShapeSupport.EditorOf(element) ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'id' is not a floor, roof or toposolid.", "Pass a floor, a roof or a toposolid (query_elements).");

    private static Element Resolve(Document document, long id) =>
        (id > 0 ? document.GetElement(new ElementId(id)) : null) is { } element and (Floor or RoofBase or Toposolid)
            ? element
            : throw new BimproxyException(ErrorCodes.InvalidArguments, "'id' is not a floor, roof or toposolid of this document.", "Pass a floor, a roof or a toposolid (query_elements).");

    private static void CheckArguments(EditSlabShapeRequest request)
    {
        bool Bad(IReadOnlyList<double> p) => p.Count is not (2 or 3) || p.Any(v => !CoordinateFrameTransform.IsFinite(v) || Math.Abs(v) > 100_000) || (p.Count == 3 && Math.Abs(p[2]) > MaxOffsetMetres);
        bool BadOffsets(IReadOnlyList<SlabShapeOffset>? items) => items is not null && (items.Count > SlabShapeLimits.MaxItems || items.Any(i => !CoordinateFrameTransform.IsFinite(i.Offset) || Math.Abs(i.Offset) > MaxOffsetMetres));
        switch (request.Operation)
        {
            case SlabShapeOperations.List:
            case SlabShapeOperations.Reset:
                break;
            case SlabShapeOperations.AddPoints:
                if (request.Points is not { Count: > 0 and <= SlabShapeLimits.MaxItems } || request.Points.Any(Bad))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'points' must hold 1 to 200 points [x, y] or [x, y, offset] in metres.", "Pass for example [[2, 3, 0.2]].");
                }

                break;
            case SlabShapeOperations.SetOffsets:
                if ((request.Vertices is null && request.Creases is null) || BadOffsets(request.Vertices) || BadOffsets(request.Creases))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'vertices' or 'creases' must give up to 200 {index, offset} entries, offsets within 1000 m.", "Pass for example vertices: [{\"index\": 4, \"offset\": 0.3}].");
                }

                break;
            case SlabShapeOperations.AddSplitLine:
                if (request.From is null || request.To is null || request.From == request.To)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'from' and 'to' must be two different point indices.", "Call 'list' and pass two of its point indices.");
                }

                break;
            case SlabShapeOperations.DeletePoints:
                if (request.Indices is not { Count: > 0 and <= SlabShapeLimits.MaxItems })
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'indices' must hold 1 to 200 point indices.", "Call 'list' and pass the indices of the points to delete.");
                }

                break;
            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is unknown.", "Use list, reset, add_points, set_offsets, add_split_line or delete_points.");
        }
    }
}
