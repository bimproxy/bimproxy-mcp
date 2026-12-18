// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Geometry;

/// <summary>The slope state of one edge of a footprint roof, in internal units (feet; slope as a rise over run ratio).</summary>
/// <param name="Defines">Whether the edge defines a slope</param>
/// <param name="Ratio">Rise over run, when it does</param>
/// <param name="OverhangFeet">Overhang to put back, or null to leave it as Revit has it</param>
internal sealed record RoofEdgeState(bool Defines, double Ratio, double? OverhangFeet);

/// <summary>
/// Replaces the loops of a sketch in place, and keeps what undo needs to put them back. Lines and arcs only: a sketch with
/// any other curve is refused before it is touched, so that undo can always restore it. Pure Revit, internal feet.
/// </summary>
internal static class SketchWriter
{
    // Distance in feet under which a model curve of the sketch is the curve asked for (about 1 mm).
    private const double MatchFeet = 0.0033;

    /// <summary>The curves of a sketch as undo stores them (JSON in <see cref="BIMproxy.Core.Writes.UndoOperation.StringValue"/>).</summary>
    private sealed record StoredCurve(string Kind, double[] Start, double[] End, double[]? Through, double[]? Center, double[]? Normal, double? Radius, bool? Defines, double? Ratio, double? Overhang);

    private sealed record StoredSketch(List<List<StoredCurve>> Loops);

    /// <summary>Returns the first curve of the loops that is neither a line nor an arc, or null.</summary>
    public static Curve? FindUnsupportedCurve(SketchContent content) =>
        content.Loops.SelectMany(static loop => loop).Select(static edge => edge.Curve).FirstOrDefault(static curve => curve is not (Line or Arc));

    /// <summary>Stores the loops of a sketch, with the slope of each edge, so that <see cref="Restore"/> can draw them again.</summary>
    public static string Store(SketchContent content)
    {
        var loops = new List<List<StoredCurve>>(content.Loops.Count);
        foreach (IReadOnlyList<SketchEdge> loop in content.Loops)
        {
            loops.Add([.. loop.Select(ToStored)]);
        }

        return JsonSerializer.Serialize(new StoredSketch(loops));
    }

    /// <summary>Reads what <see cref="Store"/> wrote: the curves of each loop and the slope of each edge.</summary>
    public static (IReadOnlyList<IReadOnlyList<Curve>> Loops, IReadOnlyList<IReadOnlyList<RoofEdgeState?>> States) Load(string json)
    {
        StoredSketch stored = JsonSerializer.Deserialize<StoredSketch>(json)
            ?? throw new BimproxyException(ErrorCodes.UndoConflict, "The stored sketch cannot be read.", "Use native Ctrl+Z in Revit.");
        var loops = new List<IReadOnlyList<Curve>>(stored.Loops.Count);
        var states = new List<IReadOnlyList<RoofEdgeState?>>(stored.Loops.Count);
        foreach (List<StoredCurve> loop in stored.Loops)
        {
            loops.Add([.. loop.Select(FromStored)]);
            states.Add([.. loop.Select(static c => c.Defines is null ? null : new RoofEdgeState(c.Defines.Value, c.Ratio ?? 0, c.Overhang))]);
        }

        return (loops, states);
    }

    /// <summary>
    /// Draws <paramref name="loops"/> (the outer one first) as the sketch of <paramref name="owner"/>, in one sketch edit.
    /// For a footprint roof, <paramref name="states"/> (parallel to the loops; a null entry is an edge without slope) is set once
    /// the sketch is committed.
    /// </summary>
    public static void Replace<TRequest>(
        WriteContext<TRequest> context,
        string name,
        Element owner,
        IReadOnlyList<IReadOnlyList<Curve>> loops,
        IReadOnlyList<IReadOnlyList<RoofEdgeState?>>? states)
        where TRequest : WriteRequest
    {
        Document document = context.Document.Document;
        Sketch owned = SketchReader.SketchOf(document, owner)
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "This element has no sketch to edit.", "Use get_sketch to see whether the element has a sketch.");
        context.SketchEdit(name, owned, (doc, sketch) =>
        {
            Plane plane = sketch.SketchPlane.GetPlane();
            List<ElementId> old = [.. sketch.GetAllElements().Where(id => doc.GetElement(id) is ModelCurve)];
            foreach (IReadOnlyList<Curve> loop in loops)
            {
                foreach (Curve curve in loop)
                {
                    _ = doc.Create.NewModelCurve(OnPlane(plane, curve), sketch.SketchPlane);
                }
            }

            if (old.Count > 0)
            {
                _ = doc.Delete(old);
            }

            return 0;
        });

        if (states is not null && document.GetElement(owner.Id) is FootPrintRoof roof)
        {
            context.Transaction(name + ": slopes", () => ApplySlopes(document, roof, loops, states));
        }
    }

    /// <summary>Puts the loops and the slopes of a stored sketch back (undo).</summary>
    public static void Restore<TRequest>(WriteContext<TRequest> context, Element owner, string json)
        where TRequest : WriteRequest
    {
        (IReadOnlyList<IReadOnlyList<Curve>> loops, IReadOnlyList<IReadOnlyList<RoofEdgeState?>> states) = Load(json);
        Replace(context, "BIMproxy: restore sketch", owner, loops, owner is FootPrintRoof ? states : null);
    }

    internal static int ApplySlopes(Document document, FootPrintRoof roof, IReadOnlyList<IReadOnlyList<Curve>> loops, IReadOnlyList<IReadOnlyList<RoofEdgeState?>> states)
    {
        // Each model curve of the new sketch is matched to the curve asked for by its middle: Revit does not promise the order.
        var middles = new List<(XYZ Middle, RoofEdgeState? State)>();
        for (int l = 0; l < loops.Count; l++)
        {
            for (int c = 0; c < loops[l].Count; c++)
            {
                middles.Add((loops[l][c].Evaluate(0.5, true), l < states.Count && c < states[l].Count ? states[l][c] : null));
            }
        }

        foreach (ModelCurveArray profile in roof.GetProfiles())
        {
            foreach (ModelCurve edge in profile)
            {
                XYZ middle = edge.GeometryCurve.Evaluate(0.5, true);
                RoofEdgeState? state = middles.OrderBy(m => PlanDistance(m.Middle, middle)).First().State;
                if (state is { Defines: true })
                {
                    roof.set_DefinesSlope(edge, true);
                    roof.set_SlopeAngle(edge, state.Ratio);
                    if (state.OverhangFeet is { } overhang)
                    {
                        TrySetOverhang(roof, edge, overhang);
                    }
                }
                else
                {
                    roof.set_DefinesSlope(edge, false);
                }
            }
        }

        document.Regenerate();
        return 0;
    }

    // Revit takes an overhang only on a roof drawn by picking walls; elsewhere the value stays what Revit made it.
    private static void TrySetOverhang(FootPrintRoof roof, ModelCurve edge, double feet)
    {
        try
        {
            roof.set_Overhang(edge, feet);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return;
        }
    }

    private static StoredCurve ToStored(SketchEdge edge)
    {
        Curve curve = edge.Curve;
        double[] start = Xyz(curve.GetEndPoint(0));
        double[] end = Xyz(curve.GetEndPoint(1));
        double? ratio = edge.SlopeRatio;
        return curve is Arc arc
            ? new StoredCurve("arc", start, end, Xyz(arc.Evaluate(0.5, true)), Xyz(arc.Center), Xyz(arc.Normal), arc.Radius, edge.DefinesSlope, ratio, edge.OverhangFeet)
            : new StoredCurve("line", start, end, null, null, null, null, edge.DefinesSlope, ratio, edge.OverhangFeet);
    }

    private static Curve FromStored(StoredCurve stored)
    {
        XYZ start = Point(stored.Start);
        XYZ end = Point(stored.End);
        if (!string.Equals(stored.Kind, "arc", StringComparison.Ordinal))
        {
            return Line.CreateBound(start, end);
        }

        // A full circle starts and ends at the same point: it is drawn from its centre and radius.
        if (start.DistanceTo(end) < MatchFeet && stored.Center is not null && stored.Normal is not null && stored.Radius is { } radius)
        {
            return Arc.Create(Plane.CreateByNormalAndOrigin(Point(stored.Normal), Point(stored.Center)), radius, 0, 2 * Math.PI);
        }

        return Arc.Create(start, end, Point(stored.Through ?? throw new BimproxyException(ErrorCodes.UndoConflict, "The stored sketch has an arc without a point.", "Use native Ctrl+Z in Revit.")));
    }

    // The curve moved onto the plane of the sketch: Revit refuses a model curve that is off it, even by a hair.
    private static Curve OnPlane(Plane plane, Curve curve)
    {
        XYZ Project(XYZ p) => p - (plane.Normal * plane.Normal.DotProduct(p - plane.Origin));
        return curve is Arc arc && arc.GetEndPoint(0).DistanceTo(arc.GetEndPoint(1)) >= MatchFeet
            ? Arc.Create(Project(arc.GetEndPoint(0)), Project(arc.GetEndPoint(1)), Project(arc.Evaluate(0.5, true)))
            : curve is Line
                ? Line.CreateBound(Project(curve.GetEndPoint(0)), Project(curve.GetEndPoint(1)))
                : curve;
    }

    private static double PlanDistance(XYZ a, XYZ b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private static double[] Xyz(XYZ p) => [p.X, p.Y, p.Z];

    private static XYZ Point(double[] p) => new(p[0], p[1], p[2]);
}
