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
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_from_mass</c> (architecture, Write): walls, curtain systems and mass floors on a mass.</summary>
public sealed class CreateFromMassHandler : RevitWriteHandler<CreateFromMassRequest, CreateFromMassResult>
{
    /// <summary>Initializes a new instance.</summary>
    public CreateFromMassHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CreateFromMassTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateFromMassRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateFromMassRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateFromMassResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateFromMassResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateFromMassRequest> context)
    {
        Document document = context.Document.Document;
        CreateFromMassRequest request = context.Request;
        FamilyInstance mass = ResolveMass(document, request.MassId);
        switch (request.Operation)
        {
            case MassFaceOperations.Faces:
                return new WritePlan(0, 0, 0, DeletedElementKinds.None, "Read the faces of the mass.");
            case MassFaceOperations.Floors:
                return new WritePlan(Levels(document, request).Count, 0, 0, DeletedElementKinds.None, "Add mass floors.");
            case MassFaceOperations.Walls:
            case MassFaceOperations.CurtainSystem:
                {
                    int count = Faces(mass, request).Count;
                    return new WritePlan(request.Operation == MassFaceOperations.Walls ? count : 1, 0, 0, DeletedElementKinds.None, "Create elements on " + count.ToString(CultureInfo.InvariantCulture) + " face(s) of the mass.");
                }

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is unknown.", "Use faces, walls, curtain_system or floors.");
        }
    }

    /// <inheritdoc />
    protected override CreateFromMassResult Apply(WriteContext<CreateFromMassRequest> context)
    {
        Document document = context.Document.Document;
        CreateFromMassRequest request = context.Request;
        FamilyInstance mass = ResolveMass(document, request.MassId);
        Transform toProject = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame;
        if (request.Operation == MassFaceOperations.Faces)
        {
            List<Face> all = AllFaces(mass);
            List<MassFaceInfo> infos = all.Take(MassFaceLimits.MaxItems).Select((f, i) => Describe(i, f, toProject)).ToList();
            return new CreateFromMassResult(request.Operation, infos, [], all.Count > MassFaceLimits.MaxItems);
        }

        var created = new List<Element>();
        if (request.Operation == MassFaceOperations.Floors)
        {
            List<Level> levels = Levels(document, request);
            if (!context.IsDryRun)
            {
                context.Transaction("BIMproxy: mass floors", () =>
                {
                    foreach (Level level in levels)
                    {
                        if (document.GetElement(MassInstanceUtils.AddMassLevelDataToMassInstance(document, mass.Id, level.Id)) is { } data)
                        {
                            created.Add(data);
                        }
                    }
                });
            }
        }
        else
        {
            List<Face> faces = Faces(mass, request);
            if (!context.IsDryRun)
            {
                context.Transaction("BIMproxy: " + request.Operation, () => created.AddRange(request.Operation == MassFaceOperations.Walls ? CreateWalls(document, request, faces) : CreateCurtain(document, request, faces)));
            }
        }

        foreach (Element element in created)
        {
            context.RecordCreated(element);
        }

        return new CreateFromMassResult(request.Operation, [], created.Select(RevitElements.ToRef).ToList(), false);
    }

    private static List<Element> CreateWalls(Document document, CreateFromMassRequest request, List<Face> faces)
    {
        ElementId typeId = request.TypeId is { } id
            ? new ElementId(id)
            : document.GetDefaultElementTypeId(ElementTypeGroup.WallType);
        if (RevitElements.ToInt64(typeId) <= 0 || !FaceWall.IsWallTypeValidForFaceWall(document, typeId))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The wall type cannot be used on a face.", "Pass a basic wall type as 'typeId' (list_types, OST_Walls); stacked and curtain walls are refused.");
        }

        WallLocationLine line = request.LocationLine switch
        {
            "center" => WallLocationLine.WallCenterline,
            "finish_interior" => WallLocationLine.FinishFaceInterior,
            _ => WallLocationLine.FinishFaceExterior,
        };
        var walls = new List<Element>();
        foreach (Face face in faces)
        {
            if (!FaceWall.IsValidFaceReferenceForFaceWall(document, face.Reference))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A face cannot take a wall: horizontal faces and some curved faces are refused.", "Choose faces from the 'faces' list that are vertical or slanted.");
            }

            try
            {
                walls.Add(FaceWall.Create(document, typeId, line, face.Reference));
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused a wall on this face. " + RevitMessage.Of(ex), "Try another face or wall type.", ex);
            }
        }

        return walls;
    }

    private static List<Element> CreateCurtain(Document document, CreateFromMassRequest request, List<Face> faces)
    {
        CurtainSystemType type = (request.TypeId is { } id
            ? document.GetElement(new ElementId(id))
            : new FilteredElementCollector(document).OfClass(typeof(CurtainSystemType)).FirstOrDefault()) as CurtainSystemType
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "No curtain system type found for 'typeId'.", "Call list_types with category 'OST_CurtaSystem', or load one.");
        var references = new ReferenceArray();
        foreach (Face face in faces)
        {
            references.Append(face.Reference);
        }

        try
        {
            return document.Create.NewCurtainSystem2(references, type)
                .Select(i => document.GetElement(i))
                .Where(e => e is not null)
                .ToList();
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused a curtain system on these faces. " + RevitMessage.Of(ex), "Use faces of one mass that are not horizontal.", ex);
        }
    }

    private static List<Level> Levels(Document document, CreateFromMassRequest request)
    {
        if (request.LevelIds is not { Count: > 0 and <= MassFaceLimits.MaxItems })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'levelIds' must hold 1 to 200 level ids.", "Pass ids from list_levels.");
        }

        return request.LevelIds.Distinct().Select(id => WallSupport.ResolveLevel(document, id, "levelIds")).ToList();
    }

    private static List<Face> Faces(FamilyInstance mass, CreateFromMassRequest request)
    {
        if (request.FaceIndices is not { Count: > 0 and <= MassFaceLimits.MaxItems })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'faceIndices' must hold 1 to 200 indices of the 'faces' list.", "Call with operation 'faces' first.");
        }

        List<Face> all = AllFaces(mass);
        return request.FaceIndices.Distinct().Select(i => i >= 0 && i < all.Count
            ? all[i]
            : throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "A face index is outside the list ({0} faces).", all.Count),
                "Call with operation 'faces' and use its indices.")).ToList();
    }

    private static FamilyInstance ResolveMass(Document document, long id) =>
        (id > 0 ? document.GetElement(new ElementId(id)) : null) is FamilyInstance { Category: { } category } instance && RevitElements.ToInt64(category.Id) == (long)BuiltInCategory.OST_Mass
            ? instance
            : throw new BimproxyException(ErrorCodes.InvalidArguments, "'massId' is not a mass instance of this document.", "Pass a mass id from query_elements with category OST_Mass.");

    // The order is the one of the geometry, solid after solid: it stays the same while the mass does.
    private static List<Face> AllFaces(FamilyInstance mass)
    {
        var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
        var faces = new List<Face>();
        GeometryElement? geometry = mass.get_Geometry(options);
        if (geometry is null)
        {
            return faces;
        }

        void Collect(GeometryElement elements)
        {
            foreach (GeometryObject item in elements)
            {
                switch (item)
                {
                    case Solid solid when solid.Faces.Size > 0:
                        faces.AddRange(solid.Faces.Cast<Face>());
                        break;
                    case GeometryInstance instance:
                        Collect(instance.GetInstanceGeometry());
                        break;
                }
            }
        }

        Collect(geometry);
        return faces;
    }

    private static MassFaceInfo Describe(int index, Face face, Transform toProject)
    {
        double area = Math.Round(UnitUtils.ConvertFromInternalUnits(face.Area, UnitTypeId.SquareMeters), 3);
        if (face is PlanarFace planar)
        {
            XYZ origin = toProject.OfPoint(planar.Origin);
            XYZ normal = toProject.OfVector(planar.FaceNormal);
            return new MassFaceInfo(
                index,
                "plane",
                area,
                [Math.Round(UnitUtils.ConvertFromInternalUnits(origin.X, UnitTypeId.Meters), 3), Math.Round(UnitUtils.ConvertFromInternalUnits(origin.Y, UnitTypeId.Meters), 3), Math.Round(UnitUtils.ConvertFromInternalUnits(origin.Z, UnitTypeId.Meters), 3)],
                [Math.Round(normal.X, 4), Math.Round(normal.Y, 4), Math.Round(normal.Z, 4)]);
        }

        return new MassFaceInfo(index, face is CylindricalFace ? "cylinder" : "other", area, null, null);
    }
}
