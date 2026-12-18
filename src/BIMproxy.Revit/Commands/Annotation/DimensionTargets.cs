// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>The references of one element to dimension.</summary>
internal sealed record DimensionTarget(IReadOnlyList<Reference> References, XYZ Measure, XYZ Anchor, double Margin)
{
    /// <summary>Gets the id of the element, set by the handler.</summary>
    public long Id { get; init; }
}

/// <summary>An arc to dimension: its geometry, its own reference and the references of its two ends.</summary>
internal sealed record ArcTarget(Arc Arc, Reference Reference, Reference? Start, Reference? End);

/// <summary>A straight line in a plan: the reference to dimension, a point on it and its direction.</summary>
internal sealed record LineTarget(Reference Reference, XYZ Point, XYZ Direction);

/// <summary>The face a spot dimension is bound to and the point of the face it evaluates (internal feet).</summary>
internal sealed record SpotTarget(Reference Reference, XYZ Point);

/// <summary>Resolves the Revit references used by <c>create_dimension</c>.</summary>
internal static class DimensionTargets
{
    private const double PlanParallelTolerance = 1e-3;
    private const double ProjectedParallelTolerance = 0.01;
    private const double MinimumGap = 1e-4;
    private const double FamilyMargin = 3.0;

    /// <summary>Resolves the references of a wall, grid, family instance (door, window...) or wall opening.</summary>
    public static DimensionTarget Resolve(View view, Element? element, long id, bool edges)
    {
        switch (element)
        {
            case Grid { Curve: Line gridLine } grid:
                return new DimensionTarget([new Reference(grid)], Perpendicular(gridLine.Direction), gridLine.GetEndPoint(0), 1.0);
            case Grid:
                throw Refuse("Curved grids cannot be dimensioned in a linear dimension.", "Use kind 'radial' or 'diameter' for a curved grid.", id);
            case Wall { Location: LocationCurve { Curve: Line wallLine } } wall:
                Reference? face = ExteriorFace(wall);
                if (face is null)
                {
                    throw Refuse("The wall has no exterior face reference.", "Check that the wall is visible in the view, or dimension its grid.", id);
                }

                return new DimensionTarget([face], Perpendicular(wallLine.Direction), wallLine.GetEndPoint(0), 1.0);
            case Wall:
                throw Refuse("Curved walls cannot be dimensioned in a linear dimension.", "Use kind 'radial' or 'diameter' for a curved wall.", id);
            case FamilyInstance instance:
                return FromInstance(instance, id, edges);
            case Opening opening:
                return FromOpening(view, opening, id, edges);
            default:
                throw Refuse(
                    "Only straight walls, straight grids, doors, windows, other family instances and wall openings can be dimensioned.",
                    "Pass ids of such elements (query_elements, list_grids).",
                    id);
        }
    }

    /// <summary>Finds the reference of the arc of an element (curved wall, curved grid, model or detail arc).</summary>
    public static Reference ArcReference(View view, Element? element, long id)
    {
        Reference? reference = element switch
        {
            CurveElement { GeometryCurve: Arc arc } => arc.Reference,
            Grid { Curve: Arc arc } grid => arc.Reference ?? GridArc(view, grid)?.Reference,
            Wall { Location: LocationCurve { Curve: Arc } } wall => WallArc(view, wall)?.Reference,
            _ => null,
        };

        return reference ?? throw Refuse(
            "No arc reference could be obtained for this element.",
            "Pass a curved wall, a curved grid or a model/detail arc that is visible in the view, with kind 'radial' or 'diameter'.",
            id);
    }

    /// <summary>Finds the arc of an element with the references of its two ends (curved wall, curved grid, model or detail arc).</summary>
    public static ArcTarget ArcWithEnds(View view, Element? element, long id)
    {
        ArcTarget? target = element switch
        {
            CurveElement { GeometryCurve: Arc { Reference: { } reference } arc } => new ArcTarget(arc, reference, arc.GetEndPointReference(0), arc.GetEndPointReference(1)),
            Grid { Curve: Arc } grid => GridArc(view, grid),
            Wall { Location: LocationCurve { Curve: Arc } } wall => WallArc(view, wall),
            _ => null,
        };

        return target is { Start: not null, End: not null } ? target : throw Refuse(
            "No arc with end references could be obtained for this element.",
            "Pass a curved wall, a curved grid or a model/detail arc that is visible in the view.",
            id);
    }

    /// <summary>Finds the straight line of a wall (exterior face), grid or model/detail line, for an angular dimension.</summary>
    public static LineTarget PlanLine(Element? element, long id)
    {
        switch (element)
        {
            case Grid { Curve: Line gridLine } grid:
                return new LineTarget(new Reference(grid), gridLine.GetEndPoint(0), gridLine.Direction);
            case Wall { Location: LocationCurve { Curve: Line } } wall:
                if (ExteriorFace(wall) is { } face && wall.GetGeometryObjectFromReference(face) is PlanarFace planar)
                {
                    XYZ direction = XYZ.BasisZ.CrossProduct(planar.FaceNormal);
                    if (direction.GetLength() > PlanParallelTolerance)
                    {
                        return new LineTarget(face, planar.Origin, direction.Normalize());
                    }
                }

                throw Refuse("The wall has no vertical exterior face reference.", "Check that the wall is visible in the view, or use its grid.", id);
            case CurveElement { GeometryCurve: Line { Reference: { } lineReference } line }:
                return new LineTarget(lineReference, line.GetEndPoint(0), line.Direction);
            default:
                throw Refuse(
                    "Only straight walls, straight grids and model or detail lines can be measured in an angular dimension.",
                    "Pass the ids of two such elements.",
                    id);
        }
    }

    /// <summary>Finds the face a spot dimension is bound to and the point of it above or below (x, y) in internal feet.</summary>
    public static SpotTarget SpotReference(View view, Element? element, long id, double x, double y)
    {
        if (element is Level level)
        {
            if (view is ViewPlan)
            {
                throw Refuse("A level cannot carry a spot dimension in a plan.", "Use a section or elevation view, or pass a floor, roof or ceiling.", id);
            }

            return new SpotTarget(new Reference(level), new XYZ(x, y, level.Elevation));
        }

        IList<Reference> hostFaces = element switch
        {
            Ceiling ceiling => HostObjectUtils.GetBottomFaces(ceiling),
            Floor or RoofBase => HostObjectUtils.GetTopFaces((HostObject)element),
            _ => [],
        };

        var candidates = new List<(Reference Reference, PlanarFace Face)>();
        foreach (Reference faceReference in hostFaces)
        {
            if (element!.GetGeometryObjectFromReference(faceReference) is PlanarFace hostFace)
            {
                candidates.Add((faceReference, hostFace));
            }
        }

        if (candidates.Count == 0 && element is not null)
        {
            var options = new Options { View = view, ComputeReferences = true };
            GeometryElement? geometry = element.get_Geometry(options);
            if (geometry is not null)
            {
                foreach (GeometryObject geometryObject in geometry)
                {
                    if (geometryObject is not Solid solid)
                    {
                        continue;
                    }

                    foreach (Face face in solid.Faces)
                    {
                        if (face is PlanarFace { Reference: { } faceReference } planar && Math.Abs(planar.FaceNormal.Z) > 0.5)
                        {
                            candidates.Add((faceReference, planar));
                        }
                    }
                }
            }
        }

        foreach ((Reference reference, PlanarFace face) in candidates.OrderByDescending(c => c.Face.FaceNormal.Z).ThenByDescending(c => c.Face.Origin.Z))
        {
            // The point of the face above or below (x, y).
            double z = face.Origin.Z - (((face.FaceNormal.X * (x - face.Origin.X)) + (face.FaceNormal.Y * (y - face.Origin.Y))) / face.FaceNormal.Z);
            var point = new XYZ(x, y, z);
            if (face.Project(point) is { } projected && projected.Distance < 1e-3)
            {
                return new SpotTarget(reference, point);
            }
        }

        throw Refuse(
            "No horizontal or sloped face of this element lies under or over that point.",
            "Pass a floor, roof, ceiling or other element with a face at 'through' (or a level in a section or elevation).",
            id);
    }

    /// <summary>Returns true when two horizontal directions are parallel (same or opposite sense).</summary>
    public static bool AreParallel(XYZ a, XYZ b, bool projected) =>
        a.CrossProduct(b).GetLength() <= (projected ? ProjectedParallelTolerance : PlanParallelTolerance);

    private static DimensionTarget FromInstance(FamilyInstance instance, long id, bool edges)
    {
        var references = new List<Reference>();
        if (edges)
        {
            references.AddRange(instance.GetReferences(FamilyInstanceReferenceType.Left) ?? []);
            references.AddRange(instance.GetReferences(FamilyInstanceReferenceType.Right) ?? []);
            if (references.Count < 2)
            {
                throw Refuse(
                    "The family has no left and right reference planes.",
                    "Use anchor 'centre', or set 'Is Reference' of the left and right reference planes in the family.",
                    id);
            }

            references = [references.First(), references.Last()];
        }
        else
        {
            IList<Reference>? centre = instance.GetReferences(FamilyInstanceReferenceType.CenterLeftRight);
            if (centre is null || centre.Count == 0)
            {
                throw Refuse(
                    "The family has no centre (left/right) reference plane.",
                    "Use anchor 'edges', or set 'Is Reference' of the centre reference plane to 'Center (Left/Right)' in the family.",
                    id);
            }

            references.Add(centre[0]);
        }

        XYZ hand = instance.HandOrientation;
        var measure = new XYZ(hand.X, hand.Y, 0);
        if (measure.GetLength() < 0.5 || instance.Location is not LocationPoint location)
        {
            throw Refuse(
                "The element has no horizontal hand direction or no location point.",
                "Dimension doors and windows hosted in walls, or other instances placed on a point.",
                id);
        }

        return new DimensionTarget(references, measure.Normalize(), location.Point, FamilyMargin);
    }

    private static DimensionTarget FromOpening(View view, Opening opening, long id, bool edges)
    {
        if (!edges)
        {
            throw Refuse("Openings have no centre reference.", "Use anchor 'edges' to dimension the two edges of the opening.", id);
        }

        if (opening.Host is not Wall { Location: LocationCurve { Curve: Line wallLine } })
        {
            throw Refuse("Only openings of straight walls can be dimensioned.", "Pass the id of a rectangular opening cut in a straight wall.", id);
        }

        XYZ direction = new XYZ(wallLine.Direction.X, wallLine.Direction.Y, 0).Normalize();
        var candidates = new List<(double Position, Reference Reference)>();
        var options = new Options { View = view, ComputeReferences = true };
        GeometryElement? geometry = opening.get_Geometry(options);
        if (geometry is not null)
        {
            foreach (GeometryObject geometryObject in geometry)
            {
                switch (geometryObject)
                {
                    case Solid solid:
                        foreach (Face face in solid.Faces)
                        {
                            if (face is PlanarFace planar && face.Reference is { } faceReference && Math.Abs(planar.FaceNormal.DotProduct(direction)) > 0.99)
                            {
                                candidates.Add((planar.Origin.DotProduct(direction), faceReference));
                            }
                        }

                        break;
                    case Line line when line.Reference is { } lineReference && Math.Abs(line.Direction.DotProduct(direction)) < 0.01:
                        candidates.Add((line.GetEndPoint(0).DotProduct(direction), lineReference));
                        break;
                }
            }
        }

        if (candidates.Count < 2)
        {
            throw Refuse(
                "The opening edges are not available as references in this view.",
                "Use a plan or elevation view where the opening is visible, or dimension the wall instead.",
                id);
        }

        (double Position, Reference Reference) first = candidates.OrderBy(c => c.Position).First();
        (double Position, Reference Reference) last = candidates.OrderBy(c => c.Position).Last();
        if (last.Position - first.Position < MinimumGap)
        {
            throw Refuse("The opening edges coincide.", "Check the opening size.", id);
        }

        double middle = (first.Position + last.Position) / 2;
        XYZ origin = wallLine.GetEndPoint(0);
        XYZ anchor = origin + (direction * (middle - origin.DotProduct(direction)));
        return new DimensionTarget([first.Reference, last.Reference], direction, anchor, FamilyMargin);
    }

    private static ArcTarget? GridArc(View view, Grid grid)
    {
        var options = new Options { View = view, ComputeReferences = true };
        GeometryElement? geometry = grid.get_Geometry(options);
        if (geometry is null)
        {
            return null;
        }

        foreach (GeometryObject geometryObject in geometry)
        {
            if (geometryObject is Arc { Reference: { } reference } arc)
            {
                return new ArcTarget(arc, reference, arc.GetEndPointReference(0), arc.GetEndPointReference(1));
            }
        }

        return null;
    }

    private static ArcTarget? WallArc(View view, Wall wall)
    {
        var options = new Options { View = view, ComputeReferences = true };
        GeometryElement? geometry = wall.get_Geometry(options);
        if (geometry is null)
        {
            return null;
        }

        ArcTarget? best = null;
        double bestRadius = 0;
        foreach (GeometryObject geometryObject in geometry)
        {
            if (geometryObject is not Solid solid)
            {
                continue;
            }

            foreach (Edge edge in solid.Edges)
            {
                // Only arcs parallel to the view plane can be dimensioned in it.
                if (edge.AsCurve() is Arc arc && arc.Radius > bestRadius && edge.Reference is { } edgeReference
                    && Math.Abs(arc.Normal.DotProduct(view.ViewDirection)) > 0.99)
                {
                    best = new ArcTarget(arc, edgeReference, edge.GetEndPointReference(0), edge.GetEndPointReference(1));
                    bestRadius = arc.Radius;
                }
            }
        }

        return best;
    }

    private static Reference? ExteriorFace(Wall wall)
    {
        IList<Reference> faces = HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior);
        return faces.Count > 0 ? faces[0] : null;
    }

    private static XYZ Perpendicular(XYZ direction) => new XYZ(-direction.Y, direction.X, 0).Normalize();

    private static BimproxyException Refuse(string message, string hint, long id) =>
        new(ErrorCodes.InvalidArguments, message, hint, ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
}
