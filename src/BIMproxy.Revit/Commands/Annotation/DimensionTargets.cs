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

/// <summary>The references of one element to dimension, the direction in which they are measured and a point on them.</summary>
/// <param name="References">References, in the order they are measured.</param>
/// <param name="Measure">Horizontal unit direction in which the references are measured (normal to their planes).</param>
/// <param name="Anchor">A point on the element, in internal coordinates.</param>
/// <param name="Margin">Extra length (feet) the dimension line must extend beyond the anchor so that the witness lines reach it.</param>
internal sealed record DimensionTarget(IReadOnlyList<Reference> References, XYZ Measure, XYZ Anchor, double Margin)
{
    /// <summary>Gets the id of the element, set by the handler.</summary>
    public long Id { get; init; }
}

/// <summary>Resolves the Revit references used by <c>create_dimension</c>; refuses cleanly when one cannot be obtained.</summary>
internal static class DimensionTargets
{
    private const double PlanParallelTolerance = 1e-3;
    private const double ProjectedParallelTolerance = 0.01;
    private const double MinimumGap = 1e-4;
    private const double FamilyMargin = 3.0;

    /// <summary>Resolves the references of a wall, grid, family instance (door, window...) or wall opening.</summary>
    /// <param name="view">The view where the dimension is drawn.</param>
    /// <param name="element">The element, or null when the id is unknown.</param>
    /// <param name="id">The requested id, for the error details.</param>
    /// <param name="edges">True for the left and right edges of doors, windows and openings; false for their centre.</param>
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
    /// <param name="view">The view where the dimension is drawn.</param>
    /// <param name="element">The element, or null when the id is unknown.</param>
    /// <param name="id">The requested id, for the error details.</param>
    public static Reference ArcReference(View view, Element? element, long id)
    {
        Reference? reference = element switch
        {
            CurveElement { GeometryCurve: Arc arc } => arc.Reference,
            Grid { Curve: Arc arc } grid => arc.Reference ?? GridArc(view, grid),
            Wall { Location: LocationCurve { Curve: Arc } } wall => WallArc(view, wall),
            _ => null,
        };

        return reference ?? throw Refuse(
            "No arc reference could be obtained for this element.",
            "Pass a curved wall, a curved grid or a model/detail arc that is visible in the view, with kind 'radial' or 'diameter'.",
            id);
    }

    /// <summary>Returns true when two horizontal directions are parallel (same or opposite sense).</summary>
    /// <param name="a">First direction.</param>
    /// <param name="b">Second direction.</param>
    /// <param name="projected">True in a section or elevation, where directions are projected and a looser tolerance applies.</param>
    public static bool AreParallel(XYZ a, XYZ b, bool projected) =>
        a.CrossProduct(b).GetLength() <= (projected ? ProjectedParallelTolerance : PlanParallelTolerance);

    private static DimensionTarget FromInstance(FamilyInstance instance, long id, bool edges)
    {
        // FamilyInstance.GetReferences(FamilyInstanceReferenceType): since Revit 2018.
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

    private static Reference? GridArc(View view, Grid grid)
    {
        var options = new Options { View = view, ComputeReferences = true };
        GeometryElement? geometry = grid.get_Geometry(options);
        if (geometry is null)
        {
            return null;
        }

        foreach (GeometryObject geometryObject in geometry)
        {
            if (geometryObject is Arc { Reference: { } reference })
            {
                return reference;
            }
        }

        return null;
    }

    private static Reference? WallArc(View view, Wall wall)
    {
        var options = new Options { View = view, ComputeReferences = true };
        GeometryElement? geometry = wall.get_Geometry(options);
        if (geometry is null)
        {
            return null;
        }

        Reference? best = null;
        double bestRadius = 0;
        foreach (GeometryObject geometryObject in geometry)
        {
            if (geometryObject is not Solid solid)
            {
                continue;
            }

            foreach (Edge edge in solid.Edges)
            {
                // Only arcs parallel to the view plane can be dimensioned in it; the largest one is the outer face of the wall.
                if (edge.AsCurve() is Arc arc && arc.Radius > bestRadius && edge.Reference is { } edgeReference
                    && Math.Abs(arc.Normal.DotProduct(view.ViewDirection)) > 0.99)
                {
                    best = edgeReference;
                    bestRadius = arc.Radius;
                }
            }
        }

        return best;
    }

    private static Reference? ExteriorFace(Wall wall)
    {
        // HostObjectUtils.GetSideFaces: since Revit 2011.
        IList<Reference> faces = HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior);
        return faces.Count > 0 ? faces[0] : null;
    }

    private static XYZ Perpendicular(XYZ direction) => new XYZ(-direction.Y, direction.X, 0).Normalize();

    private static BimproxyException Refuse(string message, string hint, long id) =>
        new(ErrorCodes.InvalidArguments, message, hint, ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
}
