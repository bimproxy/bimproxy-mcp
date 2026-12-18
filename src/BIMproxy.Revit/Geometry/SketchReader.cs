// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Geometry;

/// <summary>Kind of sketch an element owns. The handler maps it to the contract names.</summary>
internal enum SketchKind
{
    Floor,
    Ceiling,
    RoofFootprint,
    RoofExtrusion,
    WallProfile,
    Toposolid,
    ToposolidSubdivision,
    FilledRegion,
    Other,
}

/// <summary>Why an element has no sketch to read.</summary>
internal enum SketchAbsence
{
    /// <summary>The element is not drawn from a sketch.</summary>
    NotSketchBased,

    /// <summary>The element can have a sketch and has none.</summary>
    NoSketch,

    /// <summary>The element is a type.</summary>
    ElementType,
}

/// <summary>One curve of a loop, with the slope data of a footprint roof edge. Lengths in feet.</summary>
internal sealed record SketchEdge(Curve Curve, bool? DefinesSlope = null, double? SlopeRatio = null, double? OverhangFeet = null);

/// <summary>Plane of a sketch in internal coordinates.</summary>
internal sealed record SketchPlaneData(XYZ Origin, XYZ Normal);

/// <summary>The sketch of an element, in internal units (feet) and internal coordinates.</summary>
internal sealed class SketchContent
{
    public SketchContent(SketchKind kind, ElementId? levelId, SketchPlaneData? plane, IReadOnlyList<IReadOnlyList<SketchEdge>> loops)
    {
        Kind = kind;
        LevelId = levelId;
        Plane = plane;
        Loops = loops;
    }

    public SketchKind Kind { get; }

    public ElementId? LevelId { get; }

    public SketchPlaneData? Plane { get; }

    /// <summary>Gets the loops: the outer one first, each curve starting where the previous one ends.</summary>
    public IReadOnlyList<IReadOnlyList<SketchEdge>> Loops { get; }
}

/// <summary>The answer of <see cref="SketchReader.Read"/>: a sketch, or the reason there is none.</summary>
internal sealed class SketchReading
{
    private SketchReading(SketchContent? content, SketchAbsence absence)
    {
        Content = content;
        Absence = absence;
    }

    public SketchContent? Content { get; }

    public SketchAbsence Absence { get; }

    public static SketchReading Of(SketchContent content) => new(content, SketchAbsence.NoSketch);

    public static SketchReading Without(SketchAbsence absence) => new(null, absence);
}

/// <summary>
/// Reads the sketch of a floor, ceiling, roof, wall profile, toposolid, filled region or opening. Pure Revit: no contract type,
/// so that the sketch editing and overlap tools reuse it. The element class decides the kind, never a name.
/// </summary>
internal static class SketchReader
{
    // Distances compared to chain the curves of a loop (feet, about 0.3 mm).
    private const double ChainTolerance = 1e-3;

    /// <summary>Reads the sketch of <paramref name="element"/>.</summary>
    public static SketchReading Read(Document document, Element element)
    {
        if (element is ElementType)
        {
            return SketchReading.Without(SketchAbsence.ElementType);
        }

        switch (element)
        {
            case FootPrintRoof footprint:
                return ReadFootprintRoof(document, footprint);
            case ExtrusionRoof extrusion:
                return ReadExtrusionRoof(document, extrusion);
            case FilledRegion region:
                return ReadFilledRegion(document, region);
            case Floor floor:
                return ReadSketchOwner(document, element, floor.SketchId, SketchKind.Floor);
            case Ceiling ceiling:
                return ReadSketchOwner(document, element, ceiling.SketchId, SketchKind.Ceiling);
            case Toposolid toposolid:
                return ReadSketchOwner(
                    document,
                    element,
                    toposolid.SketchId,
                    toposolid.HostTopoId == ElementId.InvalidElementId ? SketchKind.Toposolid : SketchKind.ToposolidSubdivision);
            case Wall wall:
                // A wall always can have a profile sketch: without one the answer is "no sketch", whatever the wall kind.
                return wall.SketchId == ElementId.InvalidElementId
                    ? SketchReading.Without(SketchAbsence.NoSketch)
                    : ReadSketchOwner(document, element, wall.SketchId, SketchKind.WallProfile);
            case Opening opening:
                return ReadSketchOwner(document, element, opening.SketchId, SketchKind.Other);
            default:
                return SketchReading.Without(SketchAbsence.NotSketchBased);
        }
    }

    /// <summary>Returns the sketch an element owns (the one to start a sketch edit on), or null when it has none.</summary>
    public static Sketch? SketchOf(Document document, Element element)
    {
        ElementId id = element switch
        {
            Floor floor => floor.SketchId,
            Ceiling ceiling => ceiling.SketchId,
            Wall wall => wall.SketchId,
            Toposolid toposolid => toposolid.SketchId,
            Opening opening => opening.SketchId,
            _ => ElementId.InvalidElementId,
        };
        if (id != ElementId.InvalidElementId && document.GetElement(id) is Sketch owned)
        {
            return owned;
        }

        return element is FootPrintRoof or ExtrusionRoof ? FindSketch(document, element) : null;
    }

    // Area enclosed by a loop, in square feet (curves are tessellated).
    private static double LoopArea(IReadOnlyList<SketchEdge> edges)
    {
        var points = new List<XYZ>();
        foreach (SketchEdge edge in edges)
        {
            IList<XYZ> tessellated = edge.Curve.Tessellate();
            for (int i = 0; i < tessellated.Count; i++)
            {
                if (points.Count == 0 || !points[points.Count - 1].IsAlmostEqualTo(tessellated[i]))
                {
                    points.Add(tessellated[i]);
                }
            }
        }

        // Magnitude of the vector area: the area of the polygon in its own plane.
        XYZ sum = XYZ.Zero;
        for (int i = 1; i + 1 < points.Count; i++)
        {
            sum += (points[i] - points[0]).CrossProduct(points[i + 1] - points[0]);
        }

        return sum.GetLength() / 2;
    }

    private static SketchReading ReadFootprintRoof(Document document, FootPrintRoof roof)
    {
        var loops = new List<List<SketchEdge>>();
        foreach (ModelCurveArray profile in roof.GetProfiles())
        {
            var loop = new List<SketchEdge>();
            foreach (ModelCurve modelCurve in profile)
            {
                bool defines = roof.get_DefinesSlope(modelCurve);
                loop.Add(new SketchEdge(
                    modelCurve.GeometryCurve,
                    defines,
                    defines ? roof.get_SlopeAngle(modelCurve) : null,
                    ReadOverhang(roof, modelCurve)));
            }

            loops.Add(loop);
        }

        return Build(SketchKind.RoofFootprint, roof, FindSketch(document, roof)?.SketchPlane, loops);
    }

    private static SketchReading ReadExtrusionRoof(Document document, ExtrusionRoof roof)
    {
        Sketch? sketch = FindSketch(document, roof);
        var loops = new List<List<SketchEdge>>();
        if (sketch is not null)
        {
            AddProfile(loops, sketch.Profile);
        }
        else
        {
            // The profile is an open chain of curves.
            loops.Add([.. ToEdges(roof.GetProfile())]);
        }

        return Build(SketchKind.RoofExtrusion, roof, sketch?.SketchPlane, loops);
    }

    private static SketchReading ReadFilledRegion(Document document, FilledRegion region)
    {
        var loops = new List<List<SketchEdge>>();
        foreach (CurveLoop curveLoop in region.GetBoundaries())
        {
            var loop = new List<SketchEdge>();
            foreach (Curve curve in curveLoop)
            {
                loop.Add(new SketchEdge(curve));
            }

            loops.Add(loop);
        }

        SketchPlaneData? plane = null;
        ElementId? levelId = null;
        if (document.GetElement(region.OwnerViewId) is View view)
        {
            plane = new SketchPlaneData(view.Origin, view.ViewDirection);
            levelId = view.GenLevel?.Id;
        }

        return Finish(SketchKind.FilledRegion, levelId, plane, loops);
    }

    private static SketchReading ReadSketchOwner(Document document, Element owner, ElementId sketchId, SketchKind kind)
    {
        if (sketchId == ElementId.InvalidElementId || document.GetElement(sketchId) is not Sketch sketch)
        {
            // The scope is only asked a question here: it is never started.
            using var scope = new SketchEditScope(document, "BIMproxy sketch probe");
            return SketchReading.Without(scope.IsElementWithoutSketch(owner.Id) ? SketchAbsence.NoSketch : SketchAbsence.NotSketchBased);
        }

        var loops = new List<List<SketchEdge>>();
        AddProfile(loops, sketch.Profile);
        return Build(kind, owner, sketch.SketchPlane, loops);
    }

    private static Sketch? FindSketch(Document document, Element owner)
    {
        foreach (ElementId id in owner.GetDependentElements(new ElementClassFilter(typeof(Sketch))))
        {
            if (document.GetElement(id) is Sketch sketch)
            {
                return sketch;
            }
        }

        return null;
    }

    private static void AddProfile(List<List<SketchEdge>> loops, CurveArrArray profile)
    {
        foreach (CurveArray curves in profile)
        {
            loops.Add([.. ToEdges(curves)]);
        }
    }

    private static IEnumerable<SketchEdge> ToEdges(CurveArray curves)
    {
        foreach (Curve curve in curves)
        {
            yield return new SketchEdge(curve);
        }
    }

    private static IEnumerable<SketchEdge> ToEdges(ModelCurveArray curves)
    {
        foreach (ModelCurve modelCurve in curves)
        {
            yield return new SketchEdge(modelCurve.GeometryCurve);
        }
    }

    // Only a roof drawn from walls has an overhang: Revit refuses the read on the others.
    private static double? ReadOverhang(FootPrintRoof roof, ModelCurve modelCurve)
    {
        try
        {
            return roof.get_Overhang(modelCurve);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return null;
        }
    }

    private static SketchReading Build(SketchKind kind, Element owner, SketchPlane? sketchPlane, List<List<SketchEdge>> loops)
    {
        SketchPlaneData? plane = null;
        if (sketchPlane is not null)
        {
            Plane geometry = sketchPlane.GetPlane();
            plane = new SketchPlaneData(geometry.Origin, geometry.Normal);
        }

        return Finish(kind, LevelOf(owner), plane, loops);
    }

    private static SketchReading Finish(SketchKind kind, ElementId? levelId, SketchPlaneData? plane, List<List<SketchEdge>> loops)
    {
        var ordered = new List<IReadOnlyList<SketchEdge>>(loops.Count);
        foreach (List<SketchEdge> loop in loops)
        {
            if (loop.Count > 0)
            {
                ordered.Add(Chain(loop));
            }
        }

        // The outer loop is the one that encloses the largest area; the others keep Revit's order.
        // An open chain (extrusion roof profile) is a single loop: nothing to reorder.
        if (kind != SketchKind.RoofExtrusion && ordered.Count > 1)
        {
            int outer = 0;
            double largest = LoopArea(ordered[0]);
            for (int i = 1; i < ordered.Count; i++)
            {
                double area = LoopArea(ordered[i]);
                if (area > largest)
                {
                    largest = area;
                    outer = i;
                }
            }

            if (outer > 0)
            {
                IReadOnlyList<SketchEdge> first = ordered[outer];
                ordered.RemoveAt(outer);
                ordered.Insert(0, first);
            }
        }

        plane ??= FitPlane(ordered);
        return SketchReading.Of(new SketchContent(kind, levelId, plane, ordered));
    }

    /// <summary>Turns the curves of a loop so that each one starts where the previous one ends.</summary>
    private static List<SketchEdge> Chain(List<SketchEdge> loop)
    {
        var chained = new List<SketchEdge>(loop.Count);
        for (int i = 0; i < loop.Count; i++)
        {
            SketchEdge edge = loop[i];
            bool reverse;
            if (i > 0)
            {
                XYZ previousEnd = chained[i - 1].Curve.GetEndPoint(1);
                reverse = edge.Curve.GetEndPoint(0).DistanceTo(previousEnd) > edge.Curve.GetEndPoint(1).DistanceTo(previousEnd) + ChainTolerance;
            }
            else if (loop.Count > 1)
            {
                // The first curve ends at the end of the second that is closer to it.
                Curve next = loop[1].Curve;
                double fromEnd = Math.Min(edge.Curve.GetEndPoint(1).DistanceTo(next.GetEndPoint(0)), edge.Curve.GetEndPoint(1).DistanceTo(next.GetEndPoint(1)));
                double fromStart = Math.Min(edge.Curve.GetEndPoint(0).DistanceTo(next.GetEndPoint(0)), edge.Curve.GetEndPoint(0).DistanceTo(next.GetEndPoint(1)));
                reverse = fromStart + ChainTolerance < fromEnd;
            }
            else
            {
                reverse = false;
            }

            chained.Add(reverse ? edge with { Curve = edge.Curve.CreateReversed() } : edge);
        }

        return chained;
    }

    // Level of the element: its own, else the base level of a roof or a wall (Revit leaves LevelId empty on some of them).
    private static ElementId? LevelOf(Element element)
    {
        if (element.LevelId != ElementId.InvalidElementId)
        {
            return element.LevelId;
        }

        foreach (BuiltInParameter parameter in new[]
        {
            BuiltInParameter.ROOF_BASE_LEVEL_PARAM,
            BuiltInParameter.ROOF_CONSTRAINT_LEVEL_PARAM,
            BuiltInParameter.WALL_BASE_CONSTRAINT,
            BuiltInParameter.LEVEL_PARAM,
        })
        {
            Parameter? candidate = element.get_Parameter(parameter);
            if (candidate is { StorageType: StorageType.ElementId } && candidate.AsElementId() != ElementId.InvalidElementId)
            {
                return candidate.AsElementId();
            }
        }

        return null;
    }

    // Plane through the curves when Revit gives none: the two points farthest apart and the vertex farthest from their line.
    private static SketchPlaneData? FitPlane(List<IReadOnlyList<SketchEdge>> loops)
    {
        var vertices = new List<XYZ>();
        foreach (IReadOnlyList<SketchEdge> loop in loops)
        {
            foreach (SketchEdge edge in loop)
            {
                vertices.AddRange(edge.Curve.Tessellate());
            }
        }

        if (vertices.Count < 3)
        {
            return null;
        }

        XYZ a = vertices[0];
        XYZ b = a;
        foreach (XYZ vertex in vertices)
        {
            if (vertex.DistanceTo(a) > b.DistanceTo(a))
            {
                b = vertex;
            }
        }

        XYZ best = XYZ.Zero;
        foreach (XYZ vertex in vertices)
        {
            XYZ cross = (b - a).CrossProduct(vertex - a);
            if (cross.GetLength() > best.GetLength())
            {
                best = cross;
            }
        }

        if (best.GetLength() < 1e-9)
        {
            return null;
        }

        XYZ normal = best.Normalize();
        return new SketchPlaneData(a, normal.Z < 0 ? -normal : normal);
    }
}
