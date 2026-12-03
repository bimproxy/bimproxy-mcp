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
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_line_based</c> (architecture, Write): line-based family instances along a polyline.</summary>
public sealed class CreateLineBasedHandler : RevitWriteHandler<CreateLineBasedRequest, CreateLineBasedResult>
{
    private const int MaxPoints = 51;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateLineBasedHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure2Tools.CreateLineBased;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateLineBasedRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateLineBasedRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateLineBasedResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateLineBasedResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateLineBasedRequest> context)
    {
        Validated v = Validate(context.Document.Document, context.Request);
        return new WritePlan(v.Lines.Count, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Create {0} line-based instance(s).", v.Lines.Count));
    }

    /// <inheritdoc />
    protected override CreateLineBasedResult Apply(WriteContext<CreateLineBasedRequest> context)
    {
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);

        List<FamilyInstance> instances = context.Transaction("BIMproxy: create line-based instances", () =>
        {
            StructureSupport.Activate(v.Symbol);
            var created = new List<FamilyInstance>(v.Lines.Count);
            foreach (Line line in v.Lines)
            {
                created.Add(Place(document, v, line));
            }

            document.Regenerate();
            return created;
        });

        foreach (FamilyInstance instance in instances)
        {
            context.RecordCreated(instance);
        }

        return new CreateLineBasedResult(
            RevitElements.ToRef(v.Symbol),
            _text.Create(v.Symbol.Name, DataClass.Technical),
            instances.Select(RevitElements.ToRef).ToList(),
            WallSupport.FeetToRoundedMetres(v.Lines.Sum(l => l.Length)));
    }

    private static FamilyInstance Place(Document document, Validated v, Line line)
    {
        try
        {
            // Creation.Document.NewFamilyInstance(Curve, FamilySymbol, Level, StructuralType): since Revit 2013.
            return document.Create.NewFamilyInstance(line, v.Symbol, v.Level, v.StructuralType);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not place the line-based instance in the current state of the model.",
                "Check that the family type is loaded and active.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused to place the family along one of the segments.",
                "Check that the family is line-based (not face-based) and that the segment is long enough.",
                ex);
        }
    }

    private static Validated Validate(Document document, CreateLineBasedRequest request)
    {
        if (request.TypeId <= 0 || document.GetElement(new ElementId(request.TypeId)) is not FamilySymbol symbol)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a family type of this document.", "Call list_types for the category of the family.");
        }

        // Family.FamilyPlacementType: since Revit 2013.
        StructuralType structuralType = symbol.Family.FamilyPlacementType switch
        {
            FamilyPlacementType.CurveBased => StructuralType.NonStructural,
            FamilyPlacementType.CurveDrivenStructural => StructuralType.Beam,
            _ => throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeId' is not a line-based family (it is not placed along a line).",
                "Use place_instance for point-based families, create_beam for beams."),
        };

        if (request.Points is not { Count: >= 2 } || request.Points.Count > MaxPoints)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'points' needs 2 to 51 points.", "For example [[0, 0], [4, 0]].");
        }

        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        double elevation = request.Elevation ?? 0;
        if (double.IsNaN(elevation) || double.IsInfinity(elevation))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'elevation' must be a finite number of metres.", "For example 2.1.");
        }

        double z = level.Elevation + WallSupport.MetresToFeet(elevation);
        List<XYZ> points = request.Points.Select(p => StructureSupport.ToInternal(document, p, z)).ToList();
        var lines = new List<Line>(points.Count - 1);
        for (int i = 0; i < points.Count - 1; i++)
        {
            lines.Add(Structure2Support.BoundLine(document, points[i], points[i + 1], "segment"));
        }

        return new Validated(symbol, level, structuralType, lines);
    }

    private sealed record Validated(FamilySymbol Symbol, Level Level, StructuralType StructuralType, List<Line> Lines);
}

/// <summary>Handler for <c>create_direct_shape</c> (architecture, Write): a DirectShape from a box or an extruded polygon.</summary>
public sealed class CreateDirectShapeHandler : RevitWriteHandler<CreateDirectShapeRequest, CreateDirectShapeResult>
{
    private const int MaxVertices = 100;
    private const int MaxMeshVertices = 60000;
    private const string DefaultCategory = "OST_GenericModel";

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateDirectShapeHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure2Tools.CreateDirectShape;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateDirectShapeRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateDirectShapeRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateDirectShapeResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateDirectShapeResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateDirectShapeRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 DirectShape.");
    }

    /// <inheritdoc />
    protected override CreateDirectShapeResult Apply(WriteContext<CreateDirectShapeRequest> context)
    {
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);

        (DirectShape shape, double volume) = context.Transaction("BIMproxy: create DirectShape", () =>
        {
            IList<GeometryObject> geometry = v.Mesh is { } mesh ? BuildMesh(mesh) : [BuildSolid(v)];
            Solid? solid = geometry.OfType<Solid>().FirstOrDefault();
            if (v.Mesh is { IsClosed: true } && solid is null)
            {
                context.Warn("mesh_not_solid", "The mesh is closed but Revit built a surface mesh, not a solid: check orientation and self-intersections. Volume is 0.");
            }

            // DirectShape.CreateElement(Document, ElementId): since Revit 2017.
            DirectShape created = DirectShape.CreateElement(document, new ElementId(v.Category));
            try
            {
                // DirectShape.SetShape(IList<GeometryObject>): since Revit 2015.
                created.SetShape(geometry);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused the geometry of the DirectShape in the current state of the model.",
                    "Retry with a simpler shape.",
                    ex);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused this geometry for the category.",
                    "Use a category that accepts solids, such as 'OST_GenericModel'.",
                    ex);
            }

            if (!string.IsNullOrWhiteSpace(v.Name))
            {
                try
                {
                    created.Name = v.Name!;
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused the name of the DirectShape.",
                        "Use a name without the characters \\ : { } [ ] | ; < > ? ` ~.",
                        ex);
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.RevitFailure,
                        "Revit refused to rename the DirectShape in its current state.",
                        "Retry without 'name'.",
                        ex);
                }
            }

            document.Regenerate();
            return (created, solid?.Volume ?? 0.0);
        });

        context.RecordCreated(shape);
        return new CreateDirectShapeResult(
            RevitElements.ToRef(shape),
            v.Category.ToString(),
            string.IsNullOrWhiteSpace(v.Name) ? null : _text.Create(shape.Name, DataClass.Technical),
            Quantities.RoundVolume(UnitUtils.ConvertFromInternalUnits(volume, UnitTypeId.CubicMeters)),
            v.Mesh is null ? v.Shape : DirectShapeKinds.Mesh,
            v.Mesh?.Triangles.Count,
            v.Mesh is null || volume > 0);
    }

    private static IList<GeometryObject> BuildMesh(MeshData mesh)
    {
        try
        {
            // TessellatedShapeBuilder: since Revit 2015 (Build since 2017). A closed mesh is built as a solid, an open one as a mesh.
            var builder = new TessellatedShapeBuilder
            {
                Target = TessellatedShapeBuilderTarget.AnyGeometry,
                Fallback = TessellatedShapeBuilderFallback.Mesh,
            };
            builder.OpenConnectedFaceSet(mesh.IsClosed);
            foreach ((int a, int b, int c) in mesh.Triangles)
            {
                // TessellatedFace(IList<XYZ>, ElementId): since Revit 2015.
                builder.AddFace(new TessellatedFace([mesh.Vertices[a], mesh.Vertices[b], mesh.Vertices[c]], ElementId.InvalidElementId));
            }

            builder.CloseConnectedFaceSet();
            builder.Build();

            // TessellatedShapeBuilderResult.GetGeometricalObjects: since Revit 2015.
            IList<GeometryObject> objects = builder.GetBuildResult().GetGeometricalObjects();
            if (objects.Count == 0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit built no geometry from this mesh.",
                    "Check that triangles are not degenerate and that the vertices are not all coplanar.");
            }

            return objects;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused this mesh as inconsistent.",
                "Remove degenerate or duplicate triangles, keep the orientation consistent and the mesh free of self-intersections.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused a triangle of this mesh.",
                "Use triangles of three distinct, non-collinear vertices larger than Revit's short-curve tolerance.",
                ex);
        }
    }

    private static MeshData ValidateMesh(Document document, CreateDirectShapeRequest request)
    {
        if (request.Points is not null || request.Height is not null || request.LevelId is not null || request.Offset is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Shape 'mesh' uses 'vertices' and 'triangles' only (project coordinates).",
                "Remove 'points', 'height', 'levelId' and 'offset'.");
        }

        if (request.Vertices is not { Count: >= 3 and <= MaxMeshVertices } vertices)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Shape 'mesh' needs 3 to 60000 'vertices' [x, y, z].", "For example [[0, 0, 0], [1, 0, 0], [0, 1, 0]].");
        }

        if (request.Triangles is not { Count: >= 1 } triangles || triangles.Count > DirectShapeKinds.MaxTriangles)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Shape 'mesh' needs 1 to 20000 'triangles' [i, j, k].",
                "Split a larger mesh across several calls, or simplify it.");
        }

        Transform toInternal = AnalysisSupport.ProjectToInternal(document);
        var points = new List<XYZ>(vertices.Count);
        for (int i = 0; i < vertices.Count; i++)
        {
            if (vertices[i] is not { Count: 3 } v || v.Any(static c => double.IsNaN(c) || double.IsInfinity(c)))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "Vertex {0} is not three finite numbers [x, y, z].", i),
                    "Pass vertices as [x, y, z] in metres.");
            }

            points.Add(AnalysisSupport.ToInternal(toInternal, (v[0], v[1], v[2])));
        }

        // Application.ShortCurveTolerance: since Revit 2014.
        double tolerance = document.Application.ShortCurveTolerance;
        var faces = new List<(int, int, int)>(triangles.Count);
        var edges = new Dictionary<(int, int), int>();
        int[] welded = Weld(points, tolerance);
        for (int t = 0; t < triangles.Count; t++)
        {
            if (triangles[t] is not { Count: 3 } tri || tri.Any(i => i < 0 || i >= points.Count))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "Triangle {0} does not hold three valid vertex indices.", t),
                    "Indices are zero-based, from 0 to the number of vertices minus 1.");
            }

            (int a, int b, int c) = (tri[0], tri[1], tri[2]);
            XYZ pa = points[a];
            XYZ pb = points[b];
            XYZ pc = points[c];
            if (a == b || b == c || a == c
                || pa.DistanceTo(pb) <= tolerance || pb.DistanceTo(pc) <= tolerance || pa.DistanceTo(pc) <= tolerance
                || (pb - pa).CrossProduct(pc - pa).GetLength() <= tolerance * tolerance)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "Triangle {0} is degenerate (repeated or collinear vertices, or smaller than Revit's tolerance).", t),
                    "Remove degenerate triangles.");
            }

            faces.Add((a, b, c));
            foreach ((int u, int w) in new[] { (welded[a], welded[b]), (welded[b], welded[c]), (welded[c], welded[a]) })
            {
                (int, int) key = u < w ? (u, w) : (w, u);
                edges[key] = edges.TryGetValue(key, out int count) ? count + 1 : 1;
            }
        }

        return new MeshData(points, faces, edges.Values.All(static count => count == 2));
    }

    /// <summary>Maps each vertex to the first vertex within <paramref name="tolerance"/>, so duplicated corners share edges.</summary>
    private static int[] Weld(List<XYZ> points, double tolerance)
    {
        var cells = new Dictionary<(long, long, long), List<int>>();
        var result = new int[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            XYZ p = points[i];
            (long cx, long cy, long cz) = ((long)Math.Floor(p.X / tolerance), (long)Math.Floor(p.Y / tolerance), (long)Math.Floor(p.Z / tolerance));
            int found = i;
            for (long dx = -1; dx <= 1 && found == i; dx++)
            {
                for (long dy = -1; dy <= 1 && found == i; dy++)
                {
                    for (long dz = -1; dz <= 1 && found == i; dz++)
                    {
                        if (cells.TryGetValue((cx + dx, cy + dy, cz + dz), out List<int>? bucket))
                        {
                            foreach (int j in bucket)
                            {
                                if (points[j].DistanceTo(p) <= tolerance)
                                {
                                    found = result[j];
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            result[i] = found;
            if (!cells.TryGetValue((cx, cy, cz), out List<int>? own))
            {
                own = [];
                cells[(cx, cy, cz)] = own;
            }

            own.Add(i);
        }

        return result;
    }

    private static Solid BuildSolid(Validated v)
    {
        try
        {
            var curves = new List<Curve>(v.Outline.Count);
            for (int i = 0; i < v.Outline.Count; i++)
            {
                curves.Add(Line.CreateBound(v.Outline[i], v.Outline[(i + 1) % v.Outline.Count]));
            }

            // CurveLoop.Create(IList<Curve>): since Revit 2013.
            var loop = CurveLoop.Create(curves);

            // GeometryCreationUtilities.CreateExtrusionGeometry(IList<CurveLoop>, XYZ, double): since Revit 2012.
            return GeometryCreationUtilities.CreateExtrusionGeometry([loop], XYZ.BasisZ, v.HeightFeet);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not build the solid.",
                "Check that the polygon is closed and does not cross itself.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The outline is not a valid closed polygon in a plane.",
                "Pass 3 or more distinct points that do not cross each other.",
                ex);
        }
    }

    private static Validated Validate(Document document, CreateDirectShapeRequest request)
    {
        if (request.Shape == DirectShapeKinds.Mesh)
        {
            ValidateName(request.Name);
            return new Validated(ResolveCategory(document, request.Category), [], 0.0, request.Name, DirectShapeKinds.Mesh, ValidateMesh(document, request));
        }

        if (request.Vertices is not null || request.Triangles is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'vertices' and 'triangles' apply to shape 'mesh' only.", "Use shape 'mesh', or remove them.");
        }

        if (request.Height is not > 0 || double.IsInfinity(request.Height.Value))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'height' must be a positive number of metres.", "For example 3.");
        }

        if (request.LevelId is not { } levelId || request.Points is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Shapes 'box' and 'extrusion' need 'points' and 'levelId'.", "Pass 'points' and a level from list_levels.");
        }

        Level level = WallSupport.ResolveLevel(document, levelId, "levelId");
        double offset = request.Offset ?? 0;
        if (double.IsNaN(offset) || double.IsInfinity(offset))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'offset' must be a finite number of metres.", "For example 0.");
        }

        double z = level.Elevation + WallSupport.MetresToFeet(offset);
        List<XYZ> outline = request.Shape switch
        {
            DirectShapeKinds.Box => BoxOutline(document, request.Points, z),
            DirectShapeKinds.Extrusion => PolygonOutline(document, request.Points, z),
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'shape'.", "Use 'box', 'extrusion' or 'mesh'."),
        };

        ValidateName(request.Name);
        BuiltInCategory category = ResolveCategory(document, request.Category);
        return new Validated(category, outline, WallSupport.MetresToFeet(request.Height.Value), request.Name, request.Shape, null);
    }

    private static void ValidateName(string? name)
    {
        // NamingUtils.IsValidName: since Revit 2015.
        if (!string.IsNullOrWhiteSpace(name) && !NamingUtils.IsValidName(name))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'name' contains characters prohibited by Revit.",
                "Remove prohibited characters (\\ : { } [ ] | ; < > ? ` ~) and retry.");
        }
    }

    private static List<XYZ> BoxOutline(Document document, IReadOnlyList<PlanPoint> points, double z)
    {
        if (points is not { Count: 2 })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Shape 'box' needs exactly two opposite corners in 'points'.", "For example [[0, 0], [4, 3]].");
        }

        double minX = Math.Min(points[0].X, points[1].X);
        double maxX = Math.Max(points[0].X, points[1].X);
        double minY = Math.Min(points[0].Y, points[1].Y);
        double maxY = Math.Max(points[0].Y, points[1].Y);
        var corners = new List<PlanPoint> { new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY) };
        return PolygonOutline(document, corners, z);
    }

    private static List<XYZ> PolygonOutline(Document document, IReadOnlyList<PlanPoint> points, double z)
    {
        if (points is not { Count: >= 3 } || points.Count > MaxVertices)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "An extrusion needs 3 to 100 points.", "For example [[0, 0], [4, 0], [4, 3]].");
        }

        if (OutlineValidator.FindSelfCrossing(points.Select(p => new Point2D(p.X, p.Y)).ToList()) is { } crossing)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The polygon crosses itself (edge {0} crosses edge {1}).",
                    crossing.First + 1,
                    crossing.Second + 1),
                "Order the points around the outline, without crossing edges.");
        }

        List<XYZ> outline = points.Select(p => StructureSupport.ToInternal(document, p, z)).ToList();

        // Application.ShortCurveTolerance: since Revit 2014.
        double tolerance = document.Application.ShortCurveTolerance;
        for (int i = 0; i < outline.Count; i++)
        {
            if (outline[i].DistanceTo(outline[(i + 1) % outline.Count]) <= tolerance)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Two consecutive points are the same.", "Remove the duplicate points.");
            }
        }

        double twiceArea = 0;
        for (int i = 0; i < outline.Count; i++)
        {
            XYZ a = outline[i];
            XYZ b = outline[(i + 1) % outline.Count];
            twiceArea += (a.X * b.Y) - (b.X * a.Y);
        }

        if (Math.Abs(twiceArea) < tolerance * tolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The polygon has no area.", "Pass points that do not all lie on one line.");
        }

        // Counter-clockwise seen from above, so the profile normal matches the upward extrusion.
        if (twiceArea < 0)
        {
            outline.Reverse();
        }

        return outline;
    }

    private static BuiltInCategory ResolveCategory(Document document, string? name)
    {
        string text = string.IsNullOrWhiteSpace(name) ? DefaultCategory : name!.Trim();
        if (!text.StartsWith("OST_", StringComparison.Ordinal) || !Enum.TryParse(text, ignoreCase: false, out BuiltInCategory category))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'category' is not a built-in category id.",
                "Use an id such as 'OST_GenericModel' or 'OST_Furniture' (see list_categories).");
        }

        // DirectShape.IsValidCategoryId(ElementId, Document): since Revit 2015.
        if (!DirectShape.IsValidCategoryId(new ElementId(category), document))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit does not allow a DirectShape in this category.",
                "Use 'OST_GenericModel' or another model category.");
        }

        return category;
    }

    private sealed record MeshData(IReadOnlyList<XYZ> Vertices, IReadOnlyList<(int A, int B, int C)> Triangles, bool IsClosed);

    private sealed record Validated(BuiltInCategory Category, List<XYZ> Outline, double HeightFeet, string? Name, string Shape, MeshData? Mesh);
}
