// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>manage_toposolid</c> (architecture, Write): create, set the points of, and sub-divide toposolids.</summary>
public sealed class ManageToposolidHandler : RevitWriteHandler<ManageToposolidRequest, ManageToposolidResult>
{
    private const string ValueNotApplied = "value_not_applied";
    private const double MaxHeightOffsetMetres = 1000;

    // A millimetre: points, elevations and offsets read back are compared with it.
    private const double ReadBackToleranceMetres = 0.001;

    private const string AreaFormat = "0.####";
    private const string LengthFormat = "0.###";
    private const int MaxListed = 20;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageToposolidHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ToposolidTools.ManageToposolid;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageToposolidRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageToposolidRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageToposolidResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageToposolidResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageToposolidRequest> context)
    {
        Document document = context.Document.Document;
        ManageToposolidRequest request = context.Request;
        switch (request.Operation)
        {
            case ToposolidOperations.Create:
                CreateInput create = ValidateCreate(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Create 1 toposolid from {0} points.", create.Points.Count));
            case ToposolidOperations.SetPoints:
                SetPointsInput set = ValidateSetPoints(document, request);
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Replace the inner points of 1 toposolid with {0} points.", set.Points.Count));
            case ToposolidOperations.SubDivide:
                _ = ValidateSubDivide(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 toposolid sub-division.");
            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override ManageToposolidResult Apply(WriteContext<ManageToposolidRequest> context)
    {
        Document document = context.Document.Document;
        ManageToposolidRequest request = context.Request;
        switch (request.Operation)
        {
            case ToposolidOperations.Create:
                return ApplyCreate(context, ValidateCreate(document, request));
            case ToposolidOperations.SetPoints:
                return ApplySetPoints(context, ValidateSetPoints(document, request));
            case ToposolidOperations.SubDivide:
                return ApplySubDivide(context, ValidateSubDivide(document, request));
            default:
                throw UnknownOperation();
        }
    }


    private ManageToposolidResult ApplyCreate(WriteContext<ManageToposolidRequest> context, CreateInput input)
    {
        Document document = context.Document.Document;
        Transform internalToProject = InternalToProject(document);
        Toposolid created = context.Transaction("BIMproxy: create toposolid", () =>
        {
            Toposolid element;
            try
            {
                element = Toposolid.Create(
                    document,
                    [CurveLoop.Create([.. input.Outline.Curves])],
                    [.. input.Points.Select(p => ToInternal(internalToProject, p))],
                    input.Type.Id,
                    input.Level.Id);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to create the toposolid from this outline and these points.",
                    "Check that the outline is one simple closed loop and that the type is a toposolid type.",
                    ex);
            }

            document.Regenerate();
            return element;
        });

        context.RecordCreated(created);
        VerifyPoints(context, created, input.Points, internalToProject);
        return Read(context, ToposolidOperations.Create, created, internalToProject, input.Level, input.Points);
    }

    private ManageToposolidResult ApplySetPoints(WriteContext<ManageToposolidRequest> context, SetPointsInput input)
    {
        Document document = context.Document.Document;
        Transform internalToProject = InternalToProject(document);
        context.EnsureEditable(input.Toposolid);
        context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(input.Toposolid.Id), input.Toposolid.UniqueId, UndoOperationKind.RestoreToposolidPoints, StringValue: CapturePoints(input.Toposolid)));
        context.Transaction("BIMproxy: set toposolid points", () =>
        {
            try
            {
                SetPoints(document, input.Toposolid, [.. input.Points.Select(p => ToInternal(internalToProject, p))]);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused these points for this toposolid.",
                    "Points must be inside the outline and one per place; a point on the outline is only accepted at a corner.",
                    ex);
            }
        });

        context.RecordModified(input.Toposolid);
        VerifyPoints(context, input.Toposolid, input.Points, internalToProject);
        return Read(context, ToposolidOperations.SetPoints, input.Toposolid, internalToProject, document.GetElement(input.Toposolid.LevelId) as Level, input.Points);
    }

    // The corners belong to the outline and cannot be deleted: they take the elevation asked at their place. Every other
    // vertex is deleted and the other points are added. Points in internal feet; none resets the shape.
    private static void SetPoints(Document document, Toposolid toposolid, List<XYZ> points)
    {
        SlabShapeEditor editor = toposolid.GetSlabShapeEditor();
        if (points.Count == 0)
        {
            if (editor.IsEnabled)
            {
                editor.ResetSlabShape();
                document.Regenerate();
            }

            return;
        }

        if (!editor.IsEnabled)
        {
            editor.Enable();
            document.Regenerate();
        }

        foreach (SlabShapeVertex vertex in Vertices(editor).Where(v => v.VertexType != SlabShapeVertexType.Corner).ToList())
        {
            _ = editor.DeletePoint(vertex);
        }

        document.Regenerate();
        double tolerance = RevitUnits.ToFeet(ReadBackToleranceMetres);
        var remaining = new List<XYZ>(points);
        int corners = Corners(editor).Count;
        for (int i = 0; i < corners && remaining.Count > 0; i++)
        {
            XYZ at = Corners(editor)[i].Position;
            int match = remaining.FindIndex(p => Math.Abs(p.X - at.X) <= tolerance && Math.Abs(p.Y - at.Y) <= tolerance);
            if (match < 0)
            {
                continue;
            }

            // The offset is relative to the flat surface: measure it at 0, then set the difference to the elevation asked.
            editor.ModifySubElement(Corners(editor)[i], 0);
            document.Regenerate();
            double flat = Corners(editor)[i].Position.Z;
            editor.ModifySubElement(Corners(editor)[i], remaining[match].Z - flat);
            document.Regenerate();
            remaining.RemoveAt(match);
        }

        if (remaining.Count > 0)
        {
            _ = editor.AddPoints([.. remaining]);
            document.Regenerate();
        }
    }

    // The vertices of the top as x,y,z;... in internal feet, empty when the shape is not editable yet.
    private static string CapturePoints(Toposolid toposolid)
    {
        SlabShapeEditor editor = toposolid.GetSlabShapeEditor();
        return editor.IsEnabled
            ? string.Join(";", Vertices(editor).Select(v => string.Join(",", new[] { v.Position.X, v.Position.Y, v.Position.Z }.Select(c => c.ToString("R", CultureInfo.InvariantCulture)))))
            : string.Empty;
    }

    /// <summary>Puts the points of a toposolid back as <see cref="CapturePoints"/> recorded them.</summary>
    internal static void Undo(Element element, UndoOperation operation)
    {
        if (element is not Toposolid toposolid)
        {
            return;
        }

        var points = new List<XYZ>();
        foreach (string text in (operation.StringValue ?? string.Empty).Split([';'], StringSplitOptions.RemoveEmptyEntries))
        {
            double[] c = [.. text.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture))];
            points.Add(new XYZ(c[0], c[1], c[2]));
        }

        SetPoints(toposolid.Document, toposolid, points);
    }
    private ManageToposolidResult ApplySubDivide(WriteContext<ManageToposolidRequest> context, SubDivideInput input)
    {
        Document document = context.Document.Document;
        Transform internalToProject = InternalToProject(document);
        double offsetFeet = RevitUnits.ToFeet(input.HeightOffsetMetres);
        Toposolid created = context.Transaction("BIMproxy: create toposolid sub-division", () =>
        {
            Toposolid element;
            try
            {
                element = ToposolidCompatibility.CreateSubDivision(input.Host, document, input.Type.Id, [CurveLoop.Create([.. input.Outline.Curves])]);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to create the sub-division from this outline.",
                    "Check that the outline is one simple closed loop inside the host and that the type is a toposolid type.",
                    ex);
            }

            ParameterWrites.SetParameterOrThrow(element.get_Parameter(ToposolidCompatibility.SubDivideHeightParameter), offsetFeet, "the height offset of the sub-division");
            if (input.Material is { } material)
            {
                ParameterWrites.SetParameterOrThrow(element.get_Parameter(BuiltInParameter.TOPOSOLID_SUBDIVIDE_MATERIAL), material.Id, "the material of the sub-division");
            }

            document.Regenerate();
            return element;
        });

        context.RecordCreated(created);
        double? held = created.get_Parameter(ToposolidCompatibility.SubDivideHeightParameter) is { } offsetParameter ? RevitUnits.ToMetres(offsetParameter.AsDouble()) : null;
        if (held is null || Math.Abs(held.Value - input.HeightOffsetMetres) > ReadBackToleranceMetres)
        {
            context.Warn(
                ValueNotApplied,
                "heightOffset: " + input.HeightOffsetMetres.ToString(LengthFormat, CultureInfo.InvariantCulture) + " m asked, Revit holds " +
                (held is { } value ? value.ToString(LengthFormat, CultureInfo.InvariantCulture) + " m." : "no offset."));
        }

        if (input.Material is { } asked && created.get_Parameter(BuiltInParameter.TOPOSOLID_SUBDIVIDE_MATERIAL)?.AsElementId() != asked.Id)
        {
            context.Warn(ValueNotApplied, "materialId: Revit holds another material on the sub-division.");
        }

        return Read(context, ToposolidOperations.SubDivide, created, internalToProject, document.GetElement(input.Host.LevelId) as Level, null);
    }

    // What Revit holds after the write: area, elevations of the top, and for a sub-division its host and offset.
    private ManageToposolidResult Read(
        WriteContext<ManageToposolidRequest> context,
        string operation,
        Toposolid toposolid,
        Transform internalToProject,
        Level? level,
        IReadOnlyList<TerrainPoint>? asked)
    {
        Document document = context.Document.Document;
        ElementType type = document.GetElement(toposolid.GetTypeId()) as ElementType
            ?? throw new BimproxyException(ErrorCodes.InternalError, "The toposolid has no type.", "Check the model in Revit.");
        double? areaFeet = toposolid.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble();
        double? area = areaFeet is > 0 ? RevitUnits.ToRoundedSquareMetres(areaFeet.Value) : null;
        (double Min, double Max)? top = TopRange(toposolid, internalToProject);
        if (asked is { Count: > 0 } && top is { } range)
        {
            double highest = asked.Max(p => p.Z);
            if (Math.Abs(range.Max - highest) > ReadBackToleranceMetres)
            {
                context.Warn(
                    ValueNotApplied,
                    "The highest point of the top is " + range.Max.ToString(LengthFormat, CultureInfo.InvariantCulture) + " m in Revit, the points ask for " + highest.ToString(LengthFormat, CultureInfo.InvariantCulture) + " m.");
            }
        }

        bool subDivision = toposolid.HostTopoId != ElementId.InvalidElementId;
        double? offset = subDivision && toposolid.get_Parameter(ToposolidCompatibility.SubDivideHeightParameter) is { } parameter
            ? RevitUnits.ToRoundedMetres(parameter.AsDouble())
            : null;
        return new ManageToposolidResult(
            Operation: operation,
            Element: RevitElements.ToRef(toposolid),
            Type: RevitElements.ToRef(type),
            TypeName: _text.Create(type.Name, DataClass.Technical),
            Level: level is null ? null : RevitElements.ToRef(level),
            Area: area,
            ZMin: top?.Min,
            ZMax: top?.Max,
            Host: subDivision && document.GetElement(toposolid.HostTopoId) is { } host ? RevitElements.ToRef(host) : null,
            HeightOffset: offset);
    }

    // The points are compared with the vertices Revit exposes: a point missing or at another elevation is reported.
    private static void VerifyPoints(WriteContext<ManageToposolidRequest> context, Toposolid toposolid, IReadOnlyList<TerrainPoint> points, Transform internalToProject)
    {
        SlabShapeEditor editor = toposolid.GetSlabShapeEditor();
        if (!editor.IsEnabled)
        {
            return;
        }

        List<XYZ> held = [.. Vertices(editor).Select(v => internalToProject.OfPoint(v.Position))];
        var wrong = new List<string>();
        for (int i = 0; i < points.Count; i++)
        {
            TerrainPoint p = points[i];
            XYZ? vertex = held.FirstOrDefault(v => Math.Abs(RevitUnits.ToMetres(v.X) - p.X) <= ReadBackToleranceMetres && Math.Abs(RevitUnits.ToMetres(v.Y) - p.Y) <= ReadBackToleranceMetres);
            if (vertex is null || Math.Abs(RevitUnits.ToMetres(vertex.Z) - p.Z) > ReadBackToleranceMetres)
            {
                wrong.Add("points[" + i.ToString(CultureInfo.InvariantCulture) + "]");
            }
        }

        if (wrong.Count > 0)
        {
            context.Warn(
                ValueNotApplied,
                wrong.Count.ToString(CultureInfo.InvariantCulture) + " point(s) are missing from the toposolid or at another elevation: " +
                string.Join(", ", wrong.Take(MaxListed)) + (wrong.Count > MaxListed ? ", ..." : string.Empty) + ".");
        }
    }

    // Lowest and highest elevation (project frame, metres) of the faces of the solid that look up.
    private static (double Min, double Max)? TopRange(Toposolid toposolid, Transform internalToProject)
    {
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false };
        double min = double.MaxValue;
        double max = double.MinValue;
        foreach (GeometryObject geometry in toposolid.get_Geometry(options))
        {
            if (geometry is not Solid { Volume: > 0 } solid)
            {
                continue;
            }

            foreach (Face face in solid.Faces)
            {
                BoundingBoxUV box = face.GetBoundingBox();
                if (face.ComputeNormal((box.Min + box.Max) / 2).Z <= 0.01)
                {
                    continue;
                }

                foreach (XYZ vertex in face.Triangulate().Vertices)
                {
                    double z = RevitUnits.ToMetres(internalToProject.OfPoint(vertex).Z);
                    min = Math.Min(min, z);
                    max = Math.Max(max, z);
                }
            }
        }

        return min > max ? null : (Math.Round(min, 3), Math.Round(max, 3));
    }

    private static List<SlabShapeVertex> Vertices(SlabShapeEditor editor)
    {
        var vertices = new List<SlabShapeVertex>();
        foreach (SlabShapeVertex vertex in editor.SlabShapeVertices)
        {
            vertices.Add(vertex);
        }

        return vertices;
    }

    private static List<SlabShapeVertex> Corners(SlabShapeEditor editor) =>
        Vertices(editor).Where(v => v.VertexType == SlabShapeVertexType.Corner).ToList();

    private static Transform InternalToProject(Document document) => CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame;

    private static XYZ ToInternal(Transform internalToProject, TerrainPoint point) =>
        internalToProject.Inverse.OfPoint(new XYZ(RevitUnits.ToFeet(point.X), RevitUnits.ToFeet(point.Y), RevitUnits.ToFeet(point.Z)));

    // Everything that can be refused is refused here, before Revit.
    private static CreateInput ValidateCreate(Document document, ManageToposolidRequest request)
    {
        Reject(request.Id is not null, "id", request.Operation);
        Reject(request.HostId is not null, "hostId", request.Operation);
        Reject(request.HeightOffset is not null, "heightOffset", request.Operation);
        Reject(request.MaterialId is not null, "materialId", request.Operation);
        Require(request.Outline is not null, "outline", request.Operation);
        Require(request.Points is not null, "points", request.Operation);
        Level level = WallSupport.ResolveLevel(document, request.LevelId ?? throw Missing("levelId", request.Operation), "levelId");
        ToposolidType type = ResolveType(document, request.TypeId, host: null);
        double minSegmentMetres = RevitUnits.ToMetres(document.Application.ShortCurveTolerance);
        OutlineSupport.Loop outline = OutlineSupport.FromPoints(request.Outline!, request.Arcs, minSegmentMetres, InternalToProject(document).Inverse, level.Elevation, "outline");
        IReadOnlyList<TerrainPoint> points = TerrainPoints.Validate(request.Points, outline.Polygon);
        return new CreateInput(level, type, new OrientedOutline(OutlineSupport.Oriented(outline, counterclockwise: true), outline.Polygon), points);
    }

    private static SetPointsInput ValidateSetPoints(Document document, ManageToposolidRequest request)
    {
        Reject(request.Outline is not null, "outline", request.Operation);
        Reject(request.Arcs is not null, "arcs", request.Operation);
        Reject(request.HostId is not null, "hostId", request.Operation);
        Reject(request.TypeId is not null, "typeId", request.Operation);
        Reject(request.LevelId is not null, "levelId", request.Operation);
        Reject(request.HeightOffset is not null, "heightOffset", request.Operation);
        Reject(request.MaterialId is not null, "materialId", request.Operation);
        Require(request.Points is not null, "points", request.Operation);
        Toposolid toposolid = ResolveToposolid(document, request.Id ?? throw Missing("id", request.Operation), "id");
        if (toposolid.HostTopoId != ElementId.InvalidElementId)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'id' is a sub-division: its surface follows its host.",
                "Pass the id of the host toposolid.",
                ErrorDetails.Technical(("hostId", RevitElements.ToInt64(toposolid.HostTopoId).ToString(CultureInfo.InvariantCulture))));
        }

        IReadOnlyList<Point2D> outline = ToPolygons(SketchOf(document, toposolid), InternalToProject(document)).Outer;
        return new SetPointsInput(toposolid, TerrainPoints.Validate(request.Points, outline));
    }

    private static SubDivideInput ValidateSubDivide(Document document, ManageToposolidRequest request)
    {
        Reject(request.Id is not null, "id", request.Operation);
        Reject(request.Points is not null, "points", request.Operation);
        Reject(request.LevelId is not null, "levelId", request.Operation);
        Require(request.Outline is not null, "outline", request.Operation);
        Toposolid host = ResolveToposolid(document, request.HostId ?? throw Missing("hostId", request.Operation), "hostId");
        if (host.HostTopoId != ElementId.InvalidElementId)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'hostId' is already a sub-division: it cannot be divided again.",
                "Pass the id of the toposolid it divides.",
                ErrorDetails.Technical(("hostId", RevitElements.ToInt64(host.HostTopoId).ToString(CultureInfo.InvariantCulture))));
        }

        double offset = request.HeightOffset ?? 0;
        if (double.IsNaN(offset) || double.IsInfinity(offset) || Math.Abs(offset) > MaxHeightOffsetMetres)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'heightOffset' must be a finite number of metres (at most 1,000 m).", "For example 0.15 for a top 15 cm above the host.");
        }

        Material? material = null;
        if (request.MaterialId is { } materialId)
        {
            material = materialId > 0 ? document.GetElement(new ElementId(materialId)) as Material : null;
            if (material is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'materialId' is not a material of this document.",
                    "Call list_materials to get the material ids.",
                    ErrorDetails.Technical(("materialId", materialId.ToString(CultureInfo.InvariantCulture))));
            }
        }

        ToposolidType type = ResolveType(document, request.TypeId, host);
        Transform internalToProject = InternalToProject(document);
        double minSegmentMetres = RevitUnits.ToMetres(document.Application.ShortCurveTolerance);
        SketchContent hostSketch = SketchOf(document, host);
        double elevation = hostSketch.Plane?.Origin.Z ?? (document.GetElement(host.LevelId) as Level)?.Elevation ?? 0;
        OutlineSupport.Loop outline = OutlineSupport.FromPoints(request.Outline!, request.Arcs, minSegmentMetres, internalToProject.Inverse, elevation, "outline");

        // Inside the host, then clear of every sub-division of it.
        (IReadOnlyList<Point2D> hostOuter, IReadOnlyList<IReadOnlyList<Point2D>> hostHoles) = ToPolygons(hostSketch, internalToProject);
        double area = Math.Abs(OutlineValidator.SignedArea(outline.Polygon));
        double outside = area - OutlineOverlap.AreaOnSurface(outline.Polygon, hostOuter, hostHoles);
        if (outside > OutlineOverlap.ToleranceSquareMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The outline lies outside the host: " + outside.ToString(AreaFormat, CultureInfo.InvariantCulture) + " m2 of it is not on the host's surface.",
                "Draw the outline inside the outline of the host toposolid.",
                ErrorDetails.Technical(("hostId", RevitElements.ToInt64(host.Id).ToString(CultureInfo.InvariantCulture)), ("outsideSquareMetres", outside.ToString(AreaFormat, CultureInfo.InvariantCulture))));
        }

        foreach (ElementId id in host.GetSubDivisionIds())
        {
            if (document.GetElement(id) is not Toposolid other || SketchReader.Read(document, other).Content is not { } otherSketch)
            {
                continue;
            }

            (IReadOnlyList<Point2D> otherOuter, IReadOnlyList<IReadOnlyList<Point2D>> otherHoles) = ToPolygons(otherSketch, internalToProject);
            double overlap = OutlineOverlap.AreaOnSurface(outline.Polygon, otherOuter, otherHoles);
            if (overlap > OutlineOverlap.ToleranceSquareMetres)
            {
                string subDivisionId = RevitElements.ToInt64(other.Id).ToString(CultureInfo.InvariantCulture);
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The outline overlaps the sub-division " + subDivisionId + " by " + overlap.ToString(AreaFormat, CultureInfo.InvariantCulture) + " m2 (more than 1 cm2 is refused).",
                    "Draw the outline clear of that sub-division (touching along an edge is accepted), or use another outline.",
                    ErrorDetails.Technical(("subDivisionId", subDivisionId), ("overlapSquareMetres", overlap.ToString(AreaFormat, CultureInfo.InvariantCulture))));
            }
        }

        return new SubDivideInput(host, type, material, new OrientedOutline(OutlineSupport.Oriented(outline, counterclockwise: true), outline.Polygon), offset);
    }

    private static ToposolidType ResolveType(Document document, long? typeId, Toposolid? host)
    {
        if (typeId is { } id)
        {
            if (id > 0 && document.GetElement(new ElementId(id)) is ToposolidType given)
            {
                return given;
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeId' is not a toposolid type of this document.",
                "Call list_types with category 'OST_Toposolid', or omit 'typeId' for the default type.",
                ErrorDetails.Technical(("typeId", id.ToString(CultureInfo.InvariantCulture))));
        }

        if (host is not null && document.GetElement(host.GetTypeId()) is ToposolidType hostType)
        {
            return hostType;
        }

        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(ToposolidType)).Cast<ToposolidType>().OrderBy(t => RevitElements.ToInt64(t.Id)).FirstOrDefault()
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The model has no toposolid type.", "Load or create a toposolid type in Revit first.");
    }

    private static Toposolid ResolveToposolid(Document document, long id, string parameterName) =>
        id > 0 && document.GetElement(new ElementId(id)) is Toposolid toposolid
            ? toposolid
            : throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' is not a toposolid of this document.",
                "Use query_elements with category 'OST_Toposolid' to get the ids.",
                ErrorDetails.Technical((parameterName, id.ToString(CultureInfo.InvariantCulture))));

    private static SketchContent SketchOf(Document document, Toposolid toposolid) =>
        SketchReader.Read(document, toposolid).Content
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The toposolid has no sketch to read.", "Check that the element is a toposolid and not a copy of a face.");

    // Polygons in project metres. A curved edge is cut like the outlines of a request, so that an arc shared by two outlines
    // gives the same points on both.
    private static (IReadOnlyList<Point2D> Outer, IReadOnlyList<IReadOnlyList<Point2D>> Holes) ToPolygons(SketchContent sketch, Transform internalToProject)
    {
        var polygons = new List<IReadOnlyList<Point2D>>(sketch.Loops.Count);
        foreach (IReadOnlyList<SketchEdge> loop in sketch.Loops)
        {
            var edges = new List<OutlineEdge>(loop.Count);
            foreach (SketchEdge edge in loop)
            {
                Curve curve = edge.Curve;
                Point2D start = ToPoint(internalToProject, curve.GetEndPoint(0));
                Point2D end = ToPoint(internalToProject, curve.GetEndPoint(1));
                if (curve is Arc arc)
                {
                    Point2D through = ToPoint(internalToProject, arc.Evaluate(0.5, true));
                    bool curved = ArcMath.TryThroughPoints((start.X, start.Y), (through.X, through.Y), (end.X, end.Y), out Arc2D arc2D, out _);
                    edges.Add(curved ? new OutlineEdge(start, end, arc2D) : new OutlineEdge(start, end));
                }
                else if (curve is Line)
                {
                    edges.Add(new OutlineEdge(start, end));
                }
                else
                {
                    IList<XYZ> points = curve.Tessellate();
                    for (int i = 0; i + 1 < points.Count; i++)
                    {
                        edges.Add(new OutlineEdge(ToPoint(internalToProject, points[i]), ToPoint(internalToProject, points[i + 1])));
                    }
                }
            }

            polygons.Add(OutlineValidator.ToPolygon(edges));
        }

        return (polygons[0], polygons.Skip(1).ToList());
    }

    private static Point2D ToPoint(Transform internalToProject, XYZ point)
    {
        XYZ p = internalToProject.OfPoint(point);
        return new Point2D(RevitUnits.ToMetres(p.X), RevitUnits.ToMetres(p.Y));
    }

    private static void Reject(bool present, string argument, string operation)
    {
        if (present)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' does not belong to the operation '" + operation + "'.",
                "Leave it out; the description of manage_toposolid lists the arguments of each operation.");
        }
    }

    private static void Require(bool present, string argument, string operation)
    {
        if (!present)
        {
            throw Missing(argument, operation);
        }
    }

    private static BimproxyException Missing(string argument, string operation) =>
        new(ErrorCodes.InvalidArguments, "'" + argument + "' is required for the operation '" + operation + "'.", "The description of manage_toposolid lists the arguments of each operation.");

    private static BimproxyException UnknownOperation() =>
        new(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'create', 'set_points' or 'sub_divide'.");

    private sealed record OrientedOutline(IReadOnlyList<Curve> Curves, IReadOnlyList<Point2D> Polygon);

    private sealed record CreateInput(Level Level, ToposolidType Type, OrientedOutline Outline, IReadOnlyList<TerrainPoint> Points);

    private sealed record SetPointsInput(Toposolid Toposolid, IReadOnlyList<TerrainPoint> Points);

    private sealed record SubDivideInput(Toposolid Host, ToposolidType Type, Material? Material, OrientedOutline Outline, double HeightOffsetMetres);
}
