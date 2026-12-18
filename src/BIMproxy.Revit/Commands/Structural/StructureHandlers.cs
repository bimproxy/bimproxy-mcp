// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Annotation;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>create_column</c> (structure, Write).</summary>
public sealed class CreateColumnHandler : RevitWriteHandler<CreateColumnRequest, CreateColumnResult>
{
    private const int MaxColumns = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateColumnHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => StructureTools.CreateColumn;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateColumnRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateColumnRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateColumnResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateColumnResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateColumnRequest> context)
    {
        Validated validated = Validate(context.Document.Document, context.Request);
        return new WritePlan(validated.Points.Count, 0, 0, DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Create {0} structural column(s).", validated.Points.Count));
    }

    /// <inheritdoc />
    protected override CreateColumnResult Apply(WriteContext<CreateColumnRequest> context)
    {
        Document document = context.Document.Document;
        CreateColumnRequest request = context.Request;
        Validated v = Validate(document, request);

        List<FamilyInstance> columns = context.Transaction("BIMproxy: create columns", () =>
        {
            StructureSupport.Activate(v.Symbol);
            var created = new List<FamilyInstance>(v.Points.Count);
            for (int i = 0; i < v.Points.Count; i++)
            {
                XYZ point = v.Points[i];
                if (v.Tops is not null)
                {
                    created.Add(CreateSlanted(document, v, point, v.Tops[i]));
                    continue;
                }

                FamilyInstance column = document.Create.NewFamilyInstance(point, v.Symbol, v.BaseLevel, StructuralType.Column);
                ParameterWrites.SetParameterOrThrow(column.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM), v.BaseLevel.Id, "a level or offset of the column");
                ParameterWrites.SetParameterOrThrow(column.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM), v.BaseOffsetFeet, "a level or offset of the column");
                ParameterWrites.SetParameterOrThrow(column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM), v.TopLevel.Id, "a level or offset of the column");
                ParameterWrites.SetParameterOrThrow(column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM), v.TopOffsetFeet, "a level or offset of the column");
                StructureSupport.Rotate(document, column, point, v.Rotation);
                created.Add(column);
            }

            document.Regenerate();
            return created;
        });

        foreach (FamilyInstance column in columns)
        {
            context.RecordCreated(column);
        }

        return new CreateColumnResult(
            RevitElements.ToRef(v.Symbol),
            _text.Create(v.Symbol.Name, DataClass.Technical),
            columns.Select(c =>
            {
                XYZ at = c.Location switch
                {
                    LocationPoint lp => lp.Point,
                    LocationCurve lc => lc.Curve.GetEndPoint(0),
                    _ => XYZ.Zero,
                };
                (double x, double y) = StructureSupport.ToProject(document, at);
                return new CreatedColumn(RevitElements.ToRef(c), x, y);
            }).ToList());
    }

    private static FamilyInstance CreateSlanted(Document document, Validated v, XYZ bottom, XYZ top)
    {
        try
        {
            return document.Create.NewFamilyInstance(Line.CreateBound(bottom, top), v.Symbol, v.BaseLevel, StructuralType.Column)
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the slanted column.", "Check that the column family supports slanted columns.");
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the slanted column.",
                "Use a structural column family that can be slanted, and distinct base and top points.",
                ex);
        }
    }

    private static Validated Validate(Document document, CreateColumnRequest request)
    {
        Level baseLevel = WallSupport.ResolveLevel(document, request.BaseLevelId, "baseLevelId");
        bool byPoints = request.Points is { Count: > 0 };
        bool byGrids = request.GridIds is { Count: > 0 };
        if (byPoints == byGrids)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'points' or 'gridIds'.", "For example {\"gridIds\": [11, 12, 13], \"baseLevelId\": 5, \"topLevelId\": 6}.");
        }

        if ((request.TopLevelId is null) == (request.Height is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'topLevelId' or 'height'.", "For example \"height\": 3.");
        }

        double baseOffset = WallSupport.MetresToFeet(request.BaseOffset ?? 0);
        Level topLevel;
        double topOffset;
        if (request.TopLevelId is { } topId)
        {
            topLevel = WallSupport.ResolveLevel(document, topId, "topLevelId");
            topOffset = WallSupport.MetresToFeet(request.TopOffset ?? 0);
        }
        else
        {
            if (request.Height is not > 0 || double.IsInfinity(request.Height.Value))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'height' must be a positive number of metres.", "For example 3.");
            }

            topLevel = baseLevel;
            topOffset = baseOffset + WallSupport.MetresToFeet(request.Height.Value);
        }

        if (topLevel.Elevation + topOffset <= baseLevel.Elevation + baseOffset + document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The column top must be above its base.", "Choose a higher top level, or a positive height.");
        }

        List<XYZ> points = byPoints
            ? request.Points!.Select(p => p is { Count: 2 }
                ? StructureSupport.ToInternal(document, p[0], p[1], baseLevel.Elevation)
                : throw new BimproxyException(ErrorCodes.InvalidArguments, "Each point is [x, y] in metres.", "For example [[0, 0], [6, 0]].")).ToList()
            : StructureSupport.GridIntersections(document, request.GridIds!).Select(p => new XYZ(p.X, p.Y, baseLevel.Elevation)).ToList();
        if (points.Count > MaxColumns)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "At most 200 columns per call.", "Split the call.");
        }

        List<XYZ>? tops = null;
        if (request.TopPoints is { } topPoints)
        {
            if (!byPoints || topPoints.Count != points.Count)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'topPoints' needs 'points' and one top point per point.", "For example \"points\": [[0, 0]], \"topPoints\": [[2, 0]].");
            }

            if (request.RotationDegrees is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'rotationDegrees' does not apply to slanted columns.", "Omit it, or place vertical columns.");
            }

            double topZ = topLevel.Elevation + topOffset;
            tops = topPoints.Select(p => p is { Count: 2 }
                ? StructureSupport.ToInternal(document, p[0], p[1], topZ)
                : throw new BimproxyException(ErrorCodes.InvalidArguments, "Each top point is [x, y] in metres.", "For example [[2, 0]].")).ToList();
            double baseZ = baseLevel.Elevation + baseOffset;
            points = points.Select(p => new XYZ(p.X, p.Y, baseZ)).ToList();
            if (points.Zip(tops, (a, b) => a.DistanceTo(b)).Any(d => d < document.Application.ShortCurveTolerance))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A slanted column has no length.", "Pass distinct base and top points.");
            }
        }

        FamilySymbol symbol = StructureSupport.ResolveSymbol(document, request.TypeId, BuiltInCategory.OST_StructuralColumns, "structural column");
        return new Validated(points, symbol, baseLevel, topLevel, baseOffset, topOffset, StructureSupport.Rotation(request.RotationDegrees), tops);
    }

    private sealed record Validated(List<XYZ> Points, FamilySymbol Symbol, Level BaseLevel, Level TopLevel, double BaseOffsetFeet, double TopOffsetFeet, double Rotation, List<XYZ>? Tops);
}

/// <summary>Handler for <c>create_beam</c> (structure, Write).</summary>
public sealed class CreateBeamHandler : RevitWriteHandler<CreateBeamRequest, CreateBeamResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateBeamHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => StructureTools.CreateBeam;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateBeamRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateBeamRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateBeamResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateBeamResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateBeamRequest> context)
    {
        BeamPlan plan = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, plan.IsBrace ? "Create 1 brace." : "Create 1 beam.");
    }

    /// <inheritdoc />
    protected override CreateBeamResult Apply(WriteContext<CreateBeamRequest> context)
    {
        Document document = context.Document.Document;
        BeamPlan plan = Validate(document, context.Request);
        (Line line, Level level, FamilySymbol symbol) = (plan.Line, plan.Level, plan.Symbol);

        FamilyInstance beam = context.Transaction(plan.IsBrace ? "BIMproxy: create brace" : "BIMproxy: create beam", () =>
        {
            StructureSupport.Activate(symbol);

            FamilyInstance created = document.Create.NewFamilyInstance(line, symbol, level, plan.IsBrace ? StructuralType.Brace : StructuralType.Beam);
            if (!plan.IsBrace)
            {
                ParameterWrites.SetParameterOrThrow(created.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION), plan.OffsetFeet, "an end elevation of the beam");
                ParameterWrites.SetParameterOrThrow(created.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION), plan.EndOffsetFeet, "an end elevation of the beam");
            }

            document.Regenerate();
            return created;
        });

        context.RecordCreated(beam);
        return new CreateBeamResult(
            RevitElements.ToRef(beam),
            RevitElements.ToRef(symbol),
            _text.Create(symbol.Name, DataClass.Technical),
            WallSupport.FeetToRoundedMetres(line.Length));
    }

    private sealed record BeamPlan(Line Line, Level Level, FamilySymbol Symbol, double OffsetFeet, double EndOffsetFeet, bool IsBrace);

    private static BeamPlan Validate(Document document, CreateBeamRequest request)
    {
        bool isBrace = string.Equals(request.Kind, BeamKinds.Brace, StringComparison.Ordinal);
        if (request.Kind is not null && !isBrace && !string.Equals(request.Kind, BeamKinds.Beam, StringComparison.Ordinal))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'kind'.", "Use 'beam' or 'brace'.");
        }

        if (!isBrace && request.EndLevelId is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'endLevelId' is for braces.", "Use kind 'brace', or 'endOffset' to slope a beam.");
        }

        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        Level endLevel = request.EndLevelId is { } endId ? WallSupport.ResolveLevel(document, endId, "endLevelId") : level;
        bool byPoints = request.Start is not null || request.End is not null;
        bool byGrids = request.AlongGridId is not null || request.BetweenGridIds is not null;
        if (byPoints == byGrids)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Pass 'start' and 'end', or 'alongGridId' and 'betweenGridIds'.",
                "For example {\"alongGridId\": 11, \"betweenGridIds\": [21, 22], \"levelId\": 6}.");
        }

        XYZ start;
        XYZ end;
        if (byPoints)
        {
            if (request.Start is null || request.End is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass both 'start' and 'end'.", "Points are in project coordinates, metres.");
            }

            start = StructureSupport.ToInternal(document, request.Start.X, request.Start.Y, level.Elevation);
            end = StructureSupport.ToInternal(document, request.End.X, request.End.Y, level.Elevation);
        }
        else
        {
            if (request.AlongGridId is null || request.BetweenGridIds is not { Count: 2 })
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'alongGridId' and exactly two 'betweenGridIds'.", "The beam runs along the first grid.");
            }

            Line along = StructureSupport.GridLine(document, request.AlongGridId.Value, "alongGridId");
            XYZ a = StructureSupport.Intersection(along, StructureSupport.GridLine(document, request.BetweenGridIds[0], "betweenGridIds")) ?? throw NotCrossing();
            XYZ b = StructureSupport.Intersection(along, StructureSupport.GridLine(document, request.BetweenGridIds[1], "betweenGridIds")) ?? throw NotCrossing();
            start = new XYZ(a.X, a.Y, level.Elevation);
            end = new XYZ(b.X, b.Y, level.Elevation);
        }

        if (start.DistanceTo(end) < document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The beam has no length (both ends are the same point).", "Pass two distinct ends.");
        }

        FamilySymbol symbol = StructureSupport.ResolveSymbol(document, request.TypeId, BuiltInCategory.OST_StructuralFraming, "structural framing");
        double offset = FiniteMetres(request.Offset ?? 0, "offset");
        double endOffset = FiniteMetres(request.EndOffset ?? offset, "endOffset");
        double offsetFeet = WallSupport.MetresToFeet(offset);
        double endOffsetFeet = WallSupport.MetresToFeet(endOffset);
        if (!isBrace)
        {
            return new BeamPlan(Line.CreateBound(start, end), level, symbol, offsetFeet, endOffsetFeet, false);
        }

        XYZ bottom = new(start.X, start.Y, level.Elevation + offsetFeet);
        XYZ top = new(end.X, end.Y, endLevel.Elevation + endOffsetFeet);
        if (Math.Abs(top.Z - bottom.Z) < document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A brace needs different elevations at its ends.", "Set 'endLevelId' or 'endOffset', or use kind 'beam'.");
        }

        return new BeamPlan(Line.CreateBound(bottom, top), level, symbol, offsetFeet, endOffsetFeet, true);
    }

    private static double FiniteMetres(double value, string name)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + name + "' must be a finite number of metres.", "For example -0.3.");
        }

        return value;
    }

    private static BimproxyException NotCrossing() =>
        new(ErrorCodes.InvalidArguments, "A grid of 'betweenGridIds' does not cross 'alongGridId'.", "Pass two grids that cross the grid the beam runs along.");
}

/// <summary>Handler for <c>place_instance</c> (architecture, Write)</summary>
public sealed class PlaceInstanceHandler : RevitWriteHandler<PlaceInstanceRequest, PlaceInstanceResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public PlaceInstanceHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => StructureTools.PlaceInstance;

    /// <inheritdoc />
    protected override JsonTypeInfo<PlaceInstanceRequest> RequestTypeInfo => ContractsJsonContext.Default.PlaceInstanceRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<PlaceInstanceResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultPlaceInstanceResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<PlaceInstanceRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request, HasReference(context));
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Place 1 family instance.");
    }

    /// <inheritdoc />
    protected override PlaceInstanceResult Apply(WriteContext<PlaceInstanceRequest> context)
    {
        Document document = context.Document.Document;
        PlaceInstanceRequest request = context.Request;
        Validated v = Validate(document, request, HasReference(context));

        FamilyInstance instance = context.Transaction("BIMproxy: place instance", () =>
        {
            StructureSupport.Activate(v.Symbol);
            FamilyInstance created;
            if (v.View is { } view)
            {
                created = PlaceInView(document, v, view);
            }
            else if (v.Face is { } face)
            {
                XYZ direction = Math.Abs(face.FaceNormal.Z) > 0.9
                    ? Transform.CreateRotation(XYZ.BasisZ, v.Rotation * Math.PI / 180).OfVector(XYZ.BasisX)
                    : Transform.CreateRotation(face.FaceNormal, v.Rotation * Math.PI / 180).OfVector(face.XVector);

                created = document.Create.NewFamilyInstance(face.Reference, v.FacePoint!, direction, v.Symbol);
            }
            else
            {
                created = document.Create.NewFamilyInstance(v.Point, v.Symbol, v.Level!, StructuralType.NonStructural);
                Parameter? elevation = created.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM);
                if (v.OffsetFeet != 0 && elevation is { IsReadOnly: false })
                {
                    ParameterWrites.SetParameterOrThrow(elevation, v.OffsetFeet, "the elevation of the element");
                }

                StructureSupport.Rotate(document, created, v.Point, v.Rotation);
            }

            document.Regenerate();
            return created;
        });

        context.RecordCreated(instance);
        return new PlaceInstanceResult(
            RevitElements.ToRef(instance),
            RevitElements.ToRef(v.Symbol),
            _text.Create(v.Symbol.Name, DataClass.Technical),
            v.Host is null ? null : RevitElements.ToRef(v.Host),
            v.Host is null ? null : v.Selector);
    }

    private static bool HasReference(WriteContext<PlaceInstanceRequest> context) =>
        PointReferenceResolver.ResolvedOf(context) is { Count: > 0 };

    private static FamilyInstance PlaceInView(Document document, Validated v, View view)
    {
        try
        {
            if (v.End is { } end)
            {
                return document.Create.NewFamilyInstance(Line.CreateBound(v.Point, end), v.Symbol, view);
            }

            FamilyInstance created = document.Create.NewFamilyInstance(v.Point, v.Symbol, view);
            if (Math.Abs(v.Rotation) > 1e-9)
            {
                ElementTransformUtils.RotateElement(document, created.Id, Line.CreateBound(v.Point, v.Point + view.ViewDirection), v.Rotation * Math.PI / 180);
            }

            return created;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit cannot place this family in this view.",
                "Check that the view accepts this family and that the point is inside the view.",
                ex);
        }
    }

    private static Validated Validate(Document document, PlaceInstanceRequest request, bool hasReference)
    {
        if (request.TypeId <= 0 || document.GetElement(new ElementId(request.TypeId)) is not FamilySymbol { Family: { } family } symbol)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a family type of this document.", "Call list_types to pick a family type.");
        }

        FamilyPlacementType placement = family.FamilyPlacementType;
        if (placement == FamilyPlacementType.OneLevelBasedHosted)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This family is hosted by a wall (door, window...).", "Use place_hosted_instance.");
        }

        double offset = request.Offset ?? 0;
        if (double.IsNaN(offset) || double.IsInfinity(offset))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'offset' must be a finite number of metres.", "For example 0.9.");
        }

        double rotation = StructureSupport.Rotation(request.RotationDegrees);
        string category = AnnotationSupport.CategoryName(symbol);
        ViewInstanceKind kind = ViewInstanceRules.Check(
            placement.ToString(),
            category,
            request.ViewId is not null,
            request.LevelId is not null,
            request.HostId is not null || request.Face is not null,
            request.End is not null,
            offset,
            rotation);
        if (kind != ViewInstanceKind.Model)
        {
            return ValidateInView(document, request, symbol, category, rotation, hasReference);
        }

        Level level = WallSupport.ResolveLevel(document, request.LevelId!.Value, "levelId");
        XYZ point = StructureSupport.ToInternal(document, request.Point.X, request.Point.Y, level.Elevation);

        if (request.Face is not null && request.HostId is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'face' needs 'hostId'.", "Pass the host element that owns the face, or omit 'face' for a level-based family.");
        }

        if (request.HostId is { } hostId)
        {
            string selector = request.Face ?? FaceSelectors.Top;
            if (selector is not (FaceSelectors.Top or FaceSelectors.Bottom or FaceSelectors.Exterior or FaceSelectors.Interior or FaceSelectors.Nearest))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'face'.", "Use 'top', 'bottom', 'exterior', 'interior' or 'nearest'.");
            }

            if (placement != FamilyPlacementType.WorkPlaneBased)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' applies to face-based families only.", "Omit 'hostId' to place the family on the level.");
            }

            Element host = hostId > 0 ? document.GetElement(new ElementId(hostId)) : null!;
            if (host is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' is not an element of this document.", "Check the id with query_elements.");
            }

            XYZ target = new(point.X, point.Y, point.Z + WallSupport.MetresToFeet(offset));
            (PlanarFace face, XYZ onFace) = SelectFace(host, selector, target)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The host has no matching planar face at this point (face '" + selector + "').",
                    "Pick a point inside the outline of the host element, another 'face', or 'nearest'. Curved faces are not supported.",
                    ErrorDetails.Technical(("face", selector)));
            return new Validated(symbol, level, point, 0, rotation, host, face, onFace, selector);
        }

        if (placement is not (FamilyPlacementType.OneLevelBased or FamilyPlacementType.TwoLevelsBased or FamilyPlacementType.WorkPlaneBased))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This family cannot be placed at a point of a level (line-based or adaptive family).",
                "Use create_line_based or create_beam for line-based families, or place this family in Revit.",
                ErrorDetails.Technical(("placementType", placement.ToString())));
        }

        return new Validated(symbol, level, point, WallSupport.MetresToFeet(offset), rotation, null, null, null, string.Empty);
    }

    private static Validated ValidateInView(Document document, PlaceInstanceRequest request, FamilySymbol symbol, string category, double rotation, bool hasReference)
    {
        if (request.ViewId is not > 0 || document.GetElement(new ElementId(request.ViewId.Value)) is not View view)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of this document.", "Call list_views or list_sheets.");
        }

        ViewInstanceRules.CheckView(view.ViewType.ToString(), view.IsTemplate, category);
        if (hasReference && view is not ViewPlan)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A grid or wall reference gives a point of the plan, not of this view.", "Pass 'point' as [x, y] from the view origin.");
        }

        XYZ point = ViewPoint(document, view, request.Point.X, request.Point.Y);
        XYZ? end = null;
        if (request.End is { } endPoint)
        {
            end = ViewPoint(document, view, endPoint.X, endPoint.Y);
            if (point.DistanceTo(end) < document.Application.ShortCurveTolerance)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'end' is too close to 'point'.", "Pass two distinct points.");
            }
        }

        return new Validated(symbol, null, point, 0, rotation, null, null, null, string.Empty, view, end);
    }

    private static XYZ ViewPoint(Document document, View view, double x, double y)
    {
        if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A point has a coordinate that is not a finite number.", "Pass [x, y] in metres.");
        }

        return AnnotationSupport.ToViewPoint(document, view, x, y);
    }

    private static (PlanarFace Face, XYZ Point)? SelectFace(Element host, string selector, XYZ point)
    {
        switch (selector)
        {
            case FaceSelectors.Top:
                return HighestUpwardFace(host, point);
            case FaceSelectors.Bottom:
                return LowestDownwardFace(host, point);
            case FaceSelectors.Exterior or FaceSelectors.Interior:
                return SideFace(host, selector == FaceSelectors.Exterior ? ShellLayerType.Exterior : ShellLayerType.Interior, point);
            default:
                return NearestFace(host, point);
        }
    }

    private static (PlanarFace Face, XYZ Point)? LowestDownwardFace(Element host, XYZ point)
    {
        var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
        (PlanarFace Face, XYZ Point)? best = null;
        foreach (Solid solid in RevitSolids.WithFaces(host.get_Geometry(options)))
        {
            foreach (Face face in solid.Faces)
            {
                // Project returns null outside the face.
                if (face is PlanarFace { FaceNormal.Z: < -0.9 } planar
                    && planar.Reference is not null
                    && planar.Project(new XYZ(point.X, point.Y, planar.Origin.Z)) is { } projection
                    && projection.Distance < 1e-6
                    && (best is null || projection.XYZPoint.Z < best.Value.Point.Z))
                {
                    best = (planar, projection.XYZPoint);
                }
            }
        }

        return best;
    }

    private static (PlanarFace Face, XYZ Point)? SideFace(Element host, ShellLayerType side, XYZ point)
    {
        if (host is not HostObject hostObject)
        {
            return null;
        }

        IList<Reference> references;
        try
        {
            references = HostObjectUtils.GetSideFaces(hostObject, side);
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return null;
        }

        foreach (Reference reference in references)
        {
            if (host.GetGeometryObjectFromReference(reference) is PlanarFace { Reference: not null } planar
                && planar.Project(point) is { } projection)
            {
                return (planar, projection.XYZPoint);
            }
        }

        return null;
    }

    private static (PlanarFace Face, XYZ Point)? NearestFace(Element host, XYZ point)
    {
        var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
        (PlanarFace Face, XYZ Point)? best = null;
        double bestDistance = double.MaxValue;
        foreach (Solid solid in RevitSolids.WithFaces(host.get_Geometry(options)))
        {
            foreach (Face face in solid.Faces)
            {
                if (face is PlanarFace { Reference: not null } planar
                    && planar.Project(point) is { } projection
                    && projection.Distance < bestDistance)
                {
                    bestDistance = projection.Distance;
                    best = (planar, projection.XYZPoint);
                }
            }
        }

        return best;
    }

    private static (PlanarFace Face, XYZ Point)? HighestUpwardFace(Element host, XYZ point)
    {
        var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
        (PlanarFace Face, XYZ Point)? best = null;
        foreach (Solid solid in RevitSolids.WithFaces(host.get_Geometry(options)))
        {
            foreach (Face face in solid.Faces)
            {
                // Project returns null outside the face.
                if (face is PlanarFace { FaceNormal.Z: > 0.9 } planar
                    && planar.Reference is not null
                    && planar.Project(new XYZ(point.X, point.Y, planar.Origin.Z)) is { } projection
                    && projection.Distance < 1e-6
                    && (best is null || projection.XYZPoint.Z > best.Value.Point.Z))
                {
                    best = (planar, projection.XYZPoint);
                }
            }
        }

        return best;
    }

    private sealed record Validated(
        FamilySymbol Symbol,
        Level? Level,
        XYZ Point,
        double OffsetFeet,
        double Rotation,
        Element? Host,
        PlanarFace? Face,
        XYZ? FacePoint,
        string Selector,
        View? View = null,
        XYZ? End = null);
}
