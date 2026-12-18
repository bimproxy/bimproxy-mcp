// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>
/// Location line, location curve and attachments of existing walls: measuring where the body is, moving the curve so
/// the body stays, and the inverse operations of <see cref="UndoOperationKind.RestoreWallState"/>.
/// </summary>
internal static class WallPlacementSupport
{
    private const string CurveKey = "curve";
    private const string AttachTopKey = "attachTop";
    private const string AttachBaseKey = "attachBase";
    private const string JoinStartKey = "joinStart";
    private const string JoinEndKey = "joinEnd";

    /// <summary>The keys of the undo operations, for the attachments of the top and of the base.</summary>
    public static string AttachKey(bool top) => top ? AttachTopKey : AttachBaseKey;

    /// <summary>Gets the location curve when it is a bound line or arc, or null (spline, ellipse, no curve).</summary>
    public static Curve? ReadSupportedCurve(Wall wall) =>
        wall.Location is LocationCurve { Curve: { IsBound: true } curve } && curve is Line or Arc ? curve : null;

    /// <summary>
    /// Gets how far the given location line lies from the centre of the wall type, in feet, positive towards the exterior face
    /// (the layers of a compound structure run from the exterior to the interior). A type without compound structure has none.
    /// </summary>
    public static double FaceOffsetFeet(WallType type, WallLocationLine line)
    {
        CompoundStructure? structure = type.GetCompoundStructure();
        if (structure is null || line == WallLocationLine.WallCenterline)
        {
            return 0.0;
        }

        double half = structure.GetWidth() / 2.0;
        IList<CompoundStructureLayer> layers = structure.GetLayers();
        int firstCore = structure.GetFirstCoreLayerIndex();
        int lastCore = structure.GetLastCoreLayerIndex();
        double exteriorFinish = 0.0;
        for (int i = 0; i < firstCore && i < layers.Count; i++)
        {
            exteriorFinish += layers[i].Width;
        }

        double interiorFinish = 0.0;
        for (int i = lastCore + 1; i < layers.Count; i++)
        {
            interiorFinish += layers[i].Width;
        }

        double coreExterior = half - exteriorFinish;
        double coreInterior = -(half - interiorFinish);
        return line switch
        {
            WallLocationLine.FinishFaceExterior => half,
            WallLocationLine.FinishFaceInterior => -half,
            WallLocationLine.CoreExterior => coreExterior,
            WallLocationLine.CoreInterior => coreInterior,
            WallLocationLine.CoreCenterline => (coreExterior + coreInterior) / 2.0,
            _ => 0.0,
        };
    }

    /// <summary>
    /// Gets the sign (1 or -1) of the exterior direction of the wall in the measure of <see cref="Shifted"/>: along the normal of a
    /// line, or in radius of an arc (positive when the exterior faces away from the centre).
    /// </summary>
    public static int ExteriorSign(Wall wall, Curve curve)
    {
        XYZ exterior = wall.Orientation;
        XYZ reference = curve is Arc arc ? (arc.Evaluate(0.5, true) - arc.Center) : Normal((Line)curve);
        XYZ flat = new(reference.X, reference.Y, 0.0);
        return exterior.DotProduct(flat) >= 0.0 ? 1 : -1;
    }

    /// <summary>
    /// Gets the lowest and highest measure of the wall body from a reference curve, in feet: along the normal of a line, or in
    /// radius from the centre of an arc. Faces are measured, so joins, openings and layers do not change it. Null without a solid.
    /// </summary>
    public static (double Min, double Max)? BodyRange(Wall wall, Curve reference)
    {
        var options = new Options { DetailLevel = ViewDetailLevel.Coarse, ComputeReferences = false };
        GeometryElement? geometry = wall.get_Geometry(options);
        if (geometry is null)
        {
            return null;
        }

        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        Func<XYZ, double> measure = Measure(reference);
        foreach (Solid solid in RevitSolids.WithVolume(geometry))
        {
            foreach (Edge edge in solid.Edges)
            {
                Curve curve = edge.AsCurve();
                foreach (XYZ end in new[] { curve.GetEndPoint(0), curve.GetEndPoint(1) })
                {
                    double value = measure(end);
                    min = Math.Min(min, value);
                    max = Math.Max(max, value);
                }
            }
        }

        return double.IsInfinity(min) ? null : (min, max);
    }

    /// <summary>Gets the point where two lines meet in plan (their infinite extensions), or null when they are nearly parallel.</summary>
    public static XYZ? Intersect(Line a, Line b)
    {
        XYZ p = a.GetEndPoint(0);
        XYZ r = new(a.Direction.X, a.Direction.Y, 0.0);
        XYZ q = b.GetEndPoint(0);
        XYZ d = new(b.Direction.X, b.Direction.Y, 0.0);
        double cross = (r.X * d.Y) - (r.Y * d.X);
        if (Math.Abs(cross) < 1e-6)
        {
            return null;
        }

        double t = (((q.X - p.X) * d.Y) - ((q.Y - p.Y) * d.X)) / cross;
        return new XYZ(p.X + (t * r.X), p.Y + (t * r.Y), p.Z);
    }

    /// <summary>Gets the measure of the reference curve itself in the measure of <see cref="BodyRange"/> (0 for a line, the radius for an arc).</summary>
    public static double ReferenceMeasure(Curve reference) => reference is Arc arc ? arc.Radius : 0.0;

    /// <summary>
    /// Gets the curve moved sideways by <paramref name="offsetFeet"/>: a line translated along its normal, an arc given
    /// a radius larger by that amount about the same centre. Null when an arc would shrink to nothing.
    /// </summary>
    public static Curve? Shifted(Curve curve, double offsetFeet, double minimumFeet)
    {
        if (curve is Line line)
        {
            XYZ shift = Normal(line) * offsetFeet;
            return Line.CreateBound(line.GetEndPoint(0) + shift, line.GetEndPoint(1) + shift);
        }

        if (curve is Arc arc)
        {
            double radius = arc.Radius + offsetFeet;
            if (radius <= minimumFeet)
            {
                return null;
            }

            double scale = radius / arc.Radius;
            XYZ centre = arc.Center;
            XYZ Scaled(XYZ point) => new(
                centre.X + ((point.X - centre.X) * scale),
                centre.Y + ((point.Y - centre.Y) * scale),
                point.Z);
            return Arc.Create(Scaled(arc.GetEndPoint(0)), Scaled(arc.GetEndPoint(1)), Scaled(arc.Evaluate(0.5, true)));
        }

        return null;
    }

    /// <summary>Captures the location curve of the wall, as the operation that puts it back.</summary>
    public static UndoOperation CaptureCurve(Wall wall, Curve curve)
    {
        XYZ a = curve.GetEndPoint(0);
        XYZ b = curve.GetEndPoint(1);
        string through = curve is Arc ? Format(curve.Evaluate(0.5, true)) : string.Empty;
        return new UndoOperation(
            RevitElements.ToInt64(wall.Id),
            wall.UniqueId,
            UndoOperationKind.RestoreWallState,
            ParameterKey: CurveKey,
            StringValue: through,
            PointA: [a.X, a.Y, a.Z],
            PointB: [b.X, b.Y, b.Z]);
    }

    /// <summary>Captures whether the wall may join at an end (0 start, 1 end), as the operation that puts it back.</summary>
    public static UndoOperation CaptureJoin(Wall wall, int end, bool allowed) => new(
        RevitElements.ToInt64(wall.Id),
        wall.UniqueId,
        UndoOperationKind.RestoreWallState,
        ParameterKey: end == 0 ? JoinStartKey : JoinEndKey,
        ValueKind: UndoValueKind.WholeNumber,
        IntValue: allowed ? 1 : 0);

    /// <summary>Captures the attachments of the top (or of the base) of the wall, as the operation that puts them back.</summary>
    public static UndoOperation CaptureAttachments(Wall wall, bool top) => new(
        RevitElements.ToInt64(wall.Id),
        wall.UniqueId,
        UndoOperationKind.RestoreWallState,
        ParameterKey: AttachKey(top),
        StringValue: string.Join(",", WallAttachmentCompatibility.GetIds(wall, top).Select(static id => id.ToString(CultureInfo.InvariantCulture))));

    /// <summary>Applies an inverse operation of <see cref="UndoOperationKind.RestoreWallState"/>.</summary>
    public static void Undo(Document document, Element element, UndoOperation operation)
    {
        if (element is not Wall wall)
        {
            return;
        }

        switch (operation.ParameterKey)
        {
            case CurveKey when wall.Location is LocationCurve location && operation.PointA is { Length: 3 } a && operation.PointB is { Length: 3 } b:
                // The location line was restored just before: Revit moves the curve with it, so it is set after.
                document.Regenerate();
                var start = new XYZ(a[0], a[1], a[2]);
                var end = new XYZ(b[0], b[1], b[2]);
                location.Curve = string.IsNullOrEmpty(operation.StringValue)
                    ? Line.CreateBound(start, end)
                    : Arc.Create(start, end, Parse(operation.StringValue!));
                break;
            case JoinStartKey or JoinEndKey when operation.IntValue is { } allowed:
                int joinEnd = operation.ParameterKey == JoinStartKey ? 0 : 1;
                if (allowed != 0)
                {
                    WallUtils.AllowWallJoinAtEnd(wall, joinEnd);
                }
                else
                {
                    WallUtils.DisallowWallJoinAtEnd(wall, joinEnd);
                }

                break;
            case AttachTopKey or AttachBaseKey when WallAttachmentCompatibility.IsSupported:
                bool top = operation.ParameterKey == AttachTopKey;
                var before = new HashSet<long>(ParseIds(operation.StringValue));
                foreach (long id in WallAttachmentCompatibility.GetIds(wall, top).Where(id => !before.Contains(id)))
                {
                    WallAttachmentCompatibility.Remove(wall, new ElementId(id), top);
                }

                var now = new HashSet<long>(WallAttachmentCompatibility.GetIds(wall, top));
                foreach (long id in before.Where(id => !now.Contains(id) && document.GetElement(new ElementId(id)) is not null))
                {
                    WallAttachmentCompatibility.Add(wall, new ElementId(id), top);
                }

                break;
        }
    }

    /// <summary>Gets the highest point of the wall, in project metres, rounded; null when it has no bounding box.</summary>
    public static double? ZMaxMetres(Wall wall, ResolvedCoordinateFrame frame)
    {
        BoundingBoxXYZ? box = wall.get_BoundingBox(null);
        if (box is null)
        {
            return null;
        }

        XYZ top = frame.InternalToFrame.OfPoint(box.Transform.OfPoint(box.Max));
        return RevitUnits.ToRoundedMetres(top.Z);
    }

    private static Func<XYZ, double> Measure(Curve reference)
    {
        if (reference is Arc arc)
        {
            XYZ centre = arc.Center;
            return point => Math.Sqrt(Math.Pow(point.X - centre.X, 2) + Math.Pow(point.Y - centre.Y, 2));
        }

        var line = (Line)reference;
        XYZ normal = Normal(line);
        XYZ origin = line.GetEndPoint(0);
        return point => (point - origin).DotProduct(normal);
    }

    private static XYZ Normal(Line line)
    {
        XYZ direction = new XYZ(line.Direction.X, line.Direction.Y, 0.0).Normalize();
        return XYZ.BasisZ.CrossProduct(direction);
    }

    private static string Format(XYZ point) => string.Join(
        ";",
        new[] { point.X, point.Y, point.Z }.Select(static value => value.ToString("R", CultureInfo.InvariantCulture)));

    private static XYZ Parse(string text)
    {
        string[] parts = text.Split(';');
        return new XYZ(
            double.Parse(parts[0], CultureInfo.InvariantCulture),
            double.Parse(parts[1], CultureInfo.InvariantCulture),
            double.Parse(parts[2], CultureInfo.InvariantCulture));
    }

    private static IEnumerable<long> ParseIds(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : text!.Split(',').Select(static part => long.Parse(part, CultureInfo.InvariantCulture));
}
