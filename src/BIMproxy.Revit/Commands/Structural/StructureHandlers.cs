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
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>create_column</c> (structure, Write).</summary>
public sealed class CreateColumnHandler : RevitWriteHandler<CreateColumnRequest, CreateColumnResult>
{
    private const int MaxColumns = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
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
            foreach (XYZ point in v.Points)
            {
                // Creation.Document.NewFamilyInstance(XYZ, FamilySymbol, Level, StructuralType): since Revit 2013.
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
                XYZ at = c.Location is LocationPoint lp ? lp.Point : XYZ.Zero;
                (double x, double y) = StructureSupport.ToProject(document, at);
                return new CreatedColumn(RevitElements.ToRef(c), x, y);
            }).ToList());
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

        FamilySymbol symbol = StructureSupport.ResolveSymbol(document, request.TypeId, BuiltInCategory.OST_StructuralColumns, "structural column");
        return new Validated(points, symbol, baseLevel, topLevel, baseOffset, topOffset, StructureSupport.Rotation(request.RotationDegrees));
    }

    private sealed record Validated(List<XYZ> Points, FamilySymbol Symbol, Level BaseLevel, Level TopLevel, double BaseOffsetFeet, double TopOffsetFeet, double Rotation);
}

/// <summary>Handler for <c>create_beam</c> (structure, Write).</summary>
public sealed class CreateBeamHandler : RevitWriteHandler<CreateBeamRequest, CreateBeamResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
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
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 beam.");
    }

    /// <inheritdoc />
    protected override CreateBeamResult Apply(WriteContext<CreateBeamRequest> context)
    {
        Document document = context.Document.Document;
        (Line line, Level level, FamilySymbol symbol, double offsetFeet) = Validate(document, context.Request);

        FamilyInstance beam = context.Transaction("BIMproxy: create beam", () =>
        {
            StructureSupport.Activate(symbol);

            // Creation.Document.NewFamilyInstance(Curve, FamilySymbol, Level, StructuralType): since Revit 2013.
            FamilyInstance created = document.Create.NewFamilyInstance(line, symbol, level, StructuralType.Beam);
            ParameterWrites.SetParameterOrThrow(created.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION), offsetFeet, "an end elevation of the beam");
            ParameterWrites.SetParameterOrThrow(created.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION), offsetFeet, "an end elevation of the beam");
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

    private static (Line Line, Level Level, FamilySymbol Symbol, double OffsetFeet) Validate(Document document, CreateBeamRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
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

        // Application.ShortCurveTolerance: since Revit 2014.
        if (start.DistanceTo(end) < document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The beam has no length (both ends are the same point).", "Pass two distinct ends.");
        }

        FamilySymbol symbol = StructureSupport.ResolveSymbol(document, request.TypeId, BuiltInCategory.OST_StructuralFraming, "structural framing");
        double offset = request.Offset ?? 0;
        if (double.IsNaN(offset) || double.IsInfinity(offset))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'offset' must be a finite number of metres.", "For example -0.3.");
        }

        // Line.CreateBound: since Revit 2014.
        return (Line.CreateBound(start, end), level, symbol, WallSupport.MetresToFeet(offset));
    }

    private static BimproxyException NotCrossing() =>
        new(ErrorCodes.InvalidArguments, "A grid of 'betweenGridIds' does not cross 'alongGridId'.", "Pass two grids that cross the grid the beam runs along.");
}

/// <summary>Handler for <c>place_instance</c> (architecture, Write): level-based or face-based family instance at a point.</summary>
public sealed class PlaceInstanceHandler : RevitWriteHandler<PlaceInstanceRequest, PlaceInstanceResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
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
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Place 1 family instance.");
    }

    /// <inheritdoc />
    protected override PlaceInstanceResult Apply(WriteContext<PlaceInstanceRequest> context)
    {
        Document document = context.Document.Document;
        PlaceInstanceRequest request = context.Request;
        Validated v = Validate(document, request);

        FamilyInstance instance = context.Transaction("BIMproxy: place instance", () =>
        {
            StructureSupport.Activate(v.Symbol);
            FamilyInstance created;
            if (v.Face is { } face)
            {
                XYZ direction = Math.Abs(face.FaceNormal.Z) > 0.9
                    ? Transform.CreateRotation(XYZ.BasisZ, v.Rotation * Math.PI / 180).OfVector(XYZ.BasisX)
                    : Transform.CreateRotation(face.FaceNormal, v.Rotation * Math.PI / 180).OfVector(face.XVector);

                // ItemFactoryBase.NewFamilyInstance(Reference, XYZ, XYZ, FamilySymbol): since Revit 2013 (face-based families).
                created = document.Create.NewFamilyInstance(face.Reference, v.FacePoint!, direction, v.Symbol);
            }
            else
            {
                // Creation.Document.NewFamilyInstance(XYZ, FamilySymbol, Level, StructuralType): since Revit 2013.
                created = document.Create.NewFamilyInstance(v.Point, v.Symbol, v.Level, StructuralType.NonStructural);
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

    private static Validated Validate(Document document, PlaceInstanceRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        if (request.TypeId <= 0 || document.GetElement(new ElementId(request.TypeId)) is not FamilySymbol { Family: { } family } symbol)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a family type of this document.", "Call list_types to pick a family type.");
        }

        // Family.FamilyPlacementType: since Revit 2013.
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
                "This family cannot be placed at a point of a level (line-based, view-based or adaptive family).",
                "Use create_beam for framing, or place this family in Revit.",
                ErrorDetails.Technical(("placementType", placement.ToString())));
        }

        return new Validated(symbol, level, point, WallSupport.MetresToFeet(offset), rotation, null, null, null, string.Empty);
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
        foreach (Solid solid in Solids(host.get_Geometry(options)))
        {
            foreach (Face face in solid.Faces)
            {
                // PlanarFace.FaceNormal and Face.Project: since Revit 2013. Project returns null outside the face.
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
            // HostObjectUtils.GetSideFaces(HostObject, ShellLayerType): since Revit 2012.
            references = HostObjectUtils.GetSideFaces(hostObject, side);
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return null;
        }

        foreach (Reference reference in references)
        {
            // Element.GetGeometryObjectFromReference: since Revit 2011.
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
        foreach (Solid solid in Solids(host.get_Geometry(options)))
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
        foreach (Solid solid in Solids(host.get_Geometry(options)))
        {
            foreach (Face face in solid.Faces)
            {
                // PlanarFace.FaceNormal and Face.Project: since Revit 2013. Project returns null outside the face.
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

    private static IEnumerable<Solid> Solids(GeometryElement? geometry)
    {
        if (geometry is null)
        {
            yield break;
        }

        foreach (GeometryObject item in geometry)
        {
            if (item is Solid { Faces.Size: > 0 } solid)
            {
                yield return solid;
            }
            else if (item is GeometryInstance instance)
            {
                foreach (Solid nested in Solids(instance.GetInstanceGeometry()))
                {
                    yield return nested;
                }
            }
        }
    }

    private sealed record Validated(
        FamilySymbol Symbol,
        Level Level,
        XYZ Point,
        double OffsetFeet,
        double Rotation,
        Element? Host,
        PlanarFace? Face,
        XYZ? FacePoint,
        string Selector);
}
