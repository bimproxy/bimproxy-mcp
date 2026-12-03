// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>place_mep_family</c> (mep, Write): MEP family instance at a point, on a level or on a host.</summary>
public sealed class PlaceMepFamilyHandler : RevitWriteHandler<PlaceMepFamilyRequest, PlaceMepFamilyResult>
{
    private static readonly BuiltInCategory[] AllowedCategories =
    [
        BuiltInCategory.OST_DuctTerminal,
        BuiltInCategory.OST_LightingFixtures,
        BuiltInCategory.OST_PlumbingFixtures,
        BuiltInCategory.OST_ElectricalEquipment,
        BuiltInCategory.OST_ElectricalFixtures,
        BuiltInCategory.OST_MechanicalEquipment,
        BuiltInCategory.OST_LightingDevices,
        BuiltInCategory.OST_DataDevices,
        BuiltInCategory.OST_FireAlarmDevices,
        BuiltInCategory.OST_CommunicationDevices,
        BuiltInCategory.OST_SecurityDevices,
        BuiltInCategory.OST_TelephoneDevices,
        BuiltInCategory.OST_NurseCallDevices,
        BuiltInCategory.OST_Sprinklers,
    ];

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public PlaceMepFamilyHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepCreationTools.PlaceMepFamily;

    /// <inheritdoc />
    protected override JsonTypeInfo<PlaceMepFamilyRequest> RequestTypeInfo => ContractsJsonContext.Default.PlaceMepFamilyRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<PlaceMepFamilyResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultPlaceMepFamilyResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<PlaceMepFamilyRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Place 1 MEP family instance.");
    }

    /// <inheritdoc />
    protected override PlaceMepFamilyResult Apply(WriteContext<PlaceMepFamilyRequest> context)
    {
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);
        FamilyInstance instance = context.Transaction("BIMproxy: place MEP family", () =>
        {
            StructureSupport.Activate(v.Symbol);
            FamilyInstance created;
            try
            {
                switch (v.Placement)
                {
                    case FamilyPlacementType.WorkPlaneBased:
                        // PlanarFace.XVector and FaceNormal: old. The reference direction lies in the face: its X axis turned about the normal.
                        XYZ direction = Transform.CreateRotation(v.Face!.FaceNormal, v.Rotation * Math.PI / 180).OfVector(v.Face.XVector);

                        // ItemFactoryBase.NewFamilyInstance(Reference, XYZ, XYZ, FamilySymbol): since Revit 2013 (face-based families).
                        created = document.Create.NewFamilyInstance(v.Face!.Reference, v.FacePoint!, direction, v.Symbol);
                        break;
                    case FamilyPlacementType.OneLevelBasedHosted:
                        // Creation.Document.NewFamilyInstance(XYZ, FamilySymbol, Element, Level, StructuralType): since Revit 2013.
                        created = document.Create.NewFamilyInstance(v.Point, v.Symbol, v.Host!, v.Level, StructuralType.NonStructural);
                        StructureSupport.Rotate(document, created, v.Point, v.Rotation);
                        break;
                    default:
                        // Creation.Document.NewFamilyInstance(XYZ, FamilySymbol, Level, StructuralType): since Revit 2013.
                        created = document.Create.NewFamilyInstance(v.Point, v.Symbol, v.Level, StructuralType.NonStructural);
                        StructureSupport.Rotate(document, created, v.Point, v.Rotation);
                        break;
                }
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to place the family: " + RevitMessage.Of(ex),
                    "Check the point, the level and, for hosted or face-based families, 'hostId'.");
            }

            document.Regenerate();
            return created;
        });

        context.RecordCreated(instance);
        Transform toProject = AnalysisSupport.InternalToProject(document);
        XYZ at = instance.Location is LocationPoint lp ? lp.Point : v.Point;
        return new PlaceMepFamilyResult(
            RevitElements.ToRef(instance),
            RevitElements.ToRef(v.Symbol),
            _text.Create(v.Symbol.Name, DataClass.Technical),
            v.Host is null ? null : RevitElements.ToRef(v.Host),
            AnalysisSupport.ToProject(toProject, at),
            MepSupport.ConnectorsOf(instance).Count(MepSupport.IsPhysical));
    }

    private static Validated Validate(Document document, PlaceMepFamilyRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        if (request.TypeId <= 0 || document.GetElement(new ElementId(request.TypeId)) is not FamilySymbol { Family: { } family } symbol)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a family type of this document.", "Call list_types to pick a family type of an MEP category.");
        }

        if (symbol.Category is null || !AllowedCategories.Contains(symbol.Category.BuiltInCategory))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This family type is not in an MEP category (air terminal, lighting, plumbing, electrical, mechanical equipment, devices).",
                "Use place_instance for other categories.",
                ErrorDetails.Technical(("category", symbol.Category?.BuiltInCategory.ToString() ?? string.Empty)));
        }

        if (request.Point is not { Count: 2 or 3 } point || point.Any(c => double.IsNaN(c) || double.IsInfinity(c)))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'point' must be [x, y] or [x, y, z] in metres.", "For example [4.5, 3, 2.7].");
        }

        double rotation = StructureSupport.Rotation(request.RotationDegrees);
        XYZ internalPoint = point.Count == 3
            ? AnalysisSupport.ToInternal(AnalysisSupport.ProjectToInternal(document), (point[0], point[1], point[2]))
            : StructureSupport.ToInternal(document, point[0], point[1], level.Elevation);

        // Family.FamilyPlacementType: since Revit 2013.
        FamilyPlacementType placement = family.FamilyPlacementType;
        Element? host = null;
        if (request.HostId is { } hostId)
        {
            host = hostId > 0 ? document.GetElement(new ElementId(hostId)) : null;
            if (host is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' is not an element of this document.", "Check the id with query_elements.");
            }
        }

        switch (placement)
        {
            case FamilyPlacementType.OneLevelBased or FamilyPlacementType.TwoLevelsBased:
                if (host is not null)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "This family is level-based: omit 'hostId'.", "The instance is placed at the point on the level.");
                }

                return new Validated(symbol, level, internalPoint, rotation, placement, null, null, null);
            case FamilyPlacementType.OneLevelBasedHosted:
                return host is null
                    ? throw new BimproxyException(ErrorCodes.InvalidArguments, "This family is hosted (wall, floor or ceiling): pass 'hostId'.", "Pass the host element that receives the instance.")
                    : new Validated(symbol, level, internalPoint, rotation, placement, host, null, null);
            case FamilyPlacementType.WorkPlaneBased:
                if (host is null)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "This face-based family needs a host: pass 'hostId' (a wall, floor or ceiling).", "The nearest face of the host to the point is used.");
                }

                (PlanarFace face, XYZ onFace) = NearestPlanarFace(host, internalPoint)
                    ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The host has no planar face to place the family on.", "Pick a wall, floor or ceiling.");
                return new Validated(symbol, level, internalPoint, rotation, placement, host, face, onFace);
            default:
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This family cannot be placed at a point (line-based, view-based or adaptive family).",
                    "Place it in Revit, or use create_mep_curve for curve-like elements.",
                    ErrorDetails.Technical(("placementType", placement.ToString())));
        }
    }

    private static (PlanarFace Face, XYZ Point)? NearestPlanarFace(Element host, XYZ point)
    {
        var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
        (PlanarFace Face, XYZ Point)? best = null;
        double bestDistance = double.MaxValue;
        GeometryElement? geometry = host.get_Geometry(options);
        if (geometry is null)
        {
            return null;
        }

        foreach (Solid solid in Solids(geometry))
        {
            foreach (Face face in solid.Faces)
            {
                if (face is not PlanarFace planar || planar.Reference is null)
                {
                    continue;
                }

                // Face.Project: no since tag (old).
                IntersectionResult? projection = planar.Project(point);
                if (projection is not null && projection.Distance < bestDistance)
                {
                    bestDistance = projection.Distance;
                    best = (planar, projection.XYZPoint);
                }
            }
        }

        return best;
    }

    private static IEnumerable<Solid> Solids(GeometryElement geometry)
    {
        foreach (GeometryObject geometryObject in geometry)
        {
            if (geometryObject is Solid { Faces.Size: > 0 } solid)
            {
                yield return solid;
            }
            else if (geometryObject is GeometryInstance instance)
            {
                foreach (Solid inner in Solids(instance.GetInstanceGeometry()))
                {
                    yield return inner;
                }
            }
        }
    }

    private sealed record Validated(
        FamilySymbol Symbol,
        Level Level,
        XYZ Point,
        double Rotation,
        FamilyPlacementType Placement,
        Element? Host,
        PlanarFace? Face,
        XYZ? FacePoint);
}
