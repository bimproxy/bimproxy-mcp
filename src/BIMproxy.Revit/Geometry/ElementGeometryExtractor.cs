// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Units;

namespace BIMproxy.Revit.Geometry;

/// <summary>
/// Extracts compact geometry summaries (bounding box, location, simplified coarse curves) for a Revit element
/// in a resolved coordinate frame, never emitting raw meshes or faces.
/// </summary>
internal static class ElementGeometryExtractor
{
    private const int MaxInstanceDepth = 16;

    /// <summary>Extracts the requested geometric detail for <paramref name="element"/>.</summary>
    /// <param name="element">Revit element.</param>
    /// <param name="frame">Resolved coordinate frame.</param>
    /// <param name="detail">Canonical detail level (<c>box</c>, <c>location</c>, or <c>curves</c>).</param>
    /// <param name="maxCurvesPerElement">Maximum simplified curves to emit when <paramref name="detail"/> is <c>curves</c>.</param>
    /// <param name="truncated">Set to true when this element's curves exceeded <paramref name="maxCurvesPerElement"/>.</param>
    /// <param name="reason">Populated when the returned summary is null.</param>
    /// <returns>The geometry summary, or null when the element has no geometry.</returns>
    public static ElementGeometrySummary? Extract(
        Element element,
        ResolvedCoordinateFrame frame,
        string detail,
        int maxCurvesPerElement,
        out bool truncated,
        out string? reason)
    {
        truncated = false;
        reason = null;

        if (element is ElementType)
        {
            reason = GeometryUnavailableReasons.ElementType;
            return null;
        }

        BoundingBox3D? box = ExtractBoundingBox(element, frame);

        LocationSummary? location = null;
        if (string.Equals(detail, GeometryDetailLevels.Location, StringComparison.Ordinal)
            || string.Equals(detail, GeometryDetailLevels.Curves, StringComparison.Ordinal))
        {
            location = ExtractLocation(element, frame);
        }

        List<CurveSummary>? curves = null;
        if (string.Equals(detail, GeometryDetailLevels.Curves, StringComparison.Ordinal))
        {
            curves = ExtractCurves(element, frame, maxCurvesPerElement, out truncated);
            if (curves.Count == 0)
            {
                curves = null;
            }
        }

        if (box is null && location is null && curves is null)
        {
            reason = GeometryUnavailableReasons.NoGeometry;
            return null;
        }

        return new ElementGeometrySummary(
            Box: box,
            Location: location,
            Curves: curves,
            Truncated: truncated ? true : null);
    }

    private static BoundingBox3D? ExtractBoundingBox(Element element, ResolvedCoordinateFrame frame)
    {
        BoundingBoxXYZ? rawBox = element.get_BoundingBox(null);
        if (rawBox is null)
        {
            return null;
        }

        XYZ min = rawBox.Min;
        XYZ max = rawBox.Max;
        if (!IsFinite(min) || !IsFinite(max) || min.X > max.X || min.Y > max.Y || min.Z > max.Z)
        {
            return null;
        }

        // BoundingBoxXYZ.Transform maps box-local space into internal model space.
        Transform boxToFrame = frame.InternalToFrame.Multiply(rawBox.Transform);

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        double maxZ = double.NegativeInfinity;

        double[] xs = [min.X, max.X];
        double[] ys = [min.Y, max.Y];
        double[] zs = [min.Z, max.Z];

        for (int ix = 0; ix < 2; ix++)
        {
            for (int iy = 0; iy < 2; iy++)
            {
                for (int iz = 0; iz < 2; iz++)
                {
                    XYZ transformedFeet = boxToFrame.OfPoint(new XYZ(xs[ix], ys[iy], zs[iz]));
                    Point3D corner = ResolvedCoordinateFrame.FeetToMetres(transformedFeet);
                    if (corner.X < minX)
                    {
                        minX = corner.X;
                    }

                    if (corner.Y < minY)
                    {
                        minY = corner.Y;
                    }

                    if (corner.Z < minZ)
                    {
                        minZ = corner.Z;
                    }

                    if (corner.X > maxX)
                    {
                        maxX = corner.X;
                    }

                    if (corner.Y > maxY)
                    {
                        maxY = corner.Y;
                    }

                    if (corner.Z > maxZ)
                    {
                        maxZ = corner.Z;
                    }
                }
            }
        }

        return new BoundingBox3D(
            new Point3D(Quantities.RoundLength(minX), Quantities.RoundLength(minY), Quantities.RoundLength(minZ)),
            new Point3D(Quantities.RoundLength(maxX), Quantities.RoundLength(maxY), Quantities.RoundLength(maxZ)));
    }

    private static LocationSummary? ExtractLocation(Element element, ResolvedCoordinateFrame frame)
    {
        Location? location = element.Location;
        if (location is LocationPoint pointLocation)
        {
            Point3D point = ResolvedCoordinateFrame.FeetToRoundedMetres(frame.InternalToFrame.OfPoint(pointLocation.Point));
            double? rotation = TryReadRotationDegrees(pointLocation, frame);
            return new LocationSummary(GeometryLocationKinds.Point, Point: point, Rotation: rotation);
        }

        if (location is LocationCurve curveLocation && curveLocation.Curve is { } curve)
        {
            CurveSummary? simplified = SimplifyCurve(curve, frame.InternalToFrame);
            if (simplified is not null)
            {
                return new LocationSummary(GeometryLocationKinds.Curve, Curve: simplified);
            }
        }

        if (element is Grid grid && grid.Curve is { } gridCurve)
        {
            CurveSummary? simplified = SimplifyCurve(gridCurve, frame.InternalToFrame);
            if (simplified is not null)
            {
                return new LocationSummary(GeometryLocationKinds.Curve, Curve: simplified);
            }
        }

        return null;
    }

    private static double? TryReadRotationDegrees(LocationPoint pointLocation, ResolvedCoordinateFrame frame)
    {
        try
        {
            double radians = pointLocation.Rotation;
            if (!CoordinateFrameTransform.IsFinite(radians))
            {
                return null;
            }

            return frame.PureTransform.TransformRotationDegrees(radians);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revit throws InvalidOperationException on LocationPoint.Rotation for element types that
            // do not support rotation (e.g. Room, Group, AssemblyInstance, SpotDimension).
            return null;
        }
    }

    private static List<CurveSummary> ExtractCurves(
        Element element,
        ResolvedCoordinateFrame frame,
        int maxCurvesPerElement,
        out bool truncated)
    {
        var curves = new List<CurveSummary>();
        truncated = false;

        using var options = new Options
        {
            DetailLevel = ViewDetailLevel.Coarse,
            ComputeReferences = false,
            IncludeNonVisibleObjects = false,
        };

        GeometryElement? geometry = element.get_Geometry(options);
        if (geometry is not null)
        {
            CollectGeometryCurves(geometry, frame.InternalToFrame, maxCurvesPerElement, depth: 0, curves, ref truncated);
        }

        // Datum grids may return no model-space GeometryElement curves without a view; expose Grid.Curve directly.
        if (curves.Count == 0 && !truncated && element is Grid grid && grid.Curve is { } gridCurve)
        {
            CurveSummary? simplified = SimplifyCurve(gridCurve, frame.InternalToFrame);
            if (simplified is not null)
            {
                curves.Add(simplified);
            }
        }

        return curves;
    }

    private static void CollectGeometryCurves(
        GeometryElement geometryElement,
        Transform currentTransform,
        int maxCurves,
        int depth,
        List<CurveSummary> curves,
        ref bool truncated)
    {
        if (depth > MaxInstanceDepth)
        {
            return;
        }

        foreach (GeometryObject obj in geometryElement)
        {
            if (truncated)
            {
                return;
            }

            switch (obj)
            {
                case Solid solid:
                    CollectSolidEdges(solid, currentTransform, maxCurves, curves, ref truncated);
                    break;

                case Curve curve:
                    TryAddCurve(curve, currentTransform, maxCurves, curves, ref truncated);
                    break;

                case PolyLine polyLine:
                    TryAddPolyLine(polyLine, currentTransform, maxCurves, curves, ref truncated);
                    break;

                case GeometryInstance instance:
                    {
                        GeometryElement? symbolGeometry = instance.GetSymbolGeometry();
                        if (symbolGeometry is not null)
                        {
                            Transform nestedTransform = currentTransform.Multiply(instance.Transform);
                            CollectGeometryCurves(symbolGeometry, nestedTransform, maxCurves, depth + 1, curves, ref truncated);
                        }

                        break;
                    }

                case GeometryElement nested:
                    CollectGeometryCurves(nested, currentTransform, maxCurves, depth + 1, curves, ref truncated);
                    break;

                default:
                    // Meshes, faces, points, and profiles are intentionally omitted (no raw mesh/face output).
                    break;
            }
        }
    }

    private static void CollectSolidEdges(
        Solid solid,
        Transform currentTransform,
        int maxCurves,
        List<CurveSummary> curves,
        ref bool truncated)
    {
        EdgeArray? edges = solid.Edges;
        if (edges is null || edges.IsEmpty)
        {
            return;
        }

        foreach (Edge edge in edges)
        {
            Curve? curve = edge.AsCurve();
            if (curve is null)
            {
                continue;
            }

            TryAddCurve(curve, currentTransform, maxCurves, curves, ref truncated);
            if (truncated)
            {
                return;
            }
        }
    }

    private static void TryAddCurve(
        Curve curve,
        Transform currentTransform,
        int maxCurves,
        List<CurveSummary> curves,
        ref bool truncated)
    {
        if (curves.Count >= maxCurves)
        {
            truncated = true;
            return;
        }

        CurveSummary? simplified = SimplifyCurve(curve, currentTransform);
        if (simplified is not null)
        {
            curves.Add(simplified);
        }
    }

    private static void TryAddPolyLine(
        PolyLine polyLine,
        Transform currentTransform,
        int maxCurves,
        List<CurveSummary> curves,
        ref bool truncated)
    {
        if (curves.Count >= maxCurves)
        {
            truncated = true;
            return;
        }

        IList<XYZ> coords = polyLine.GetCoordinates();
        if (coords.Count < 2)
        {
            return;
        }

        var points = new Point3D[coords.Count];
        for (int i = 0; i < coords.Count; i++)
        {
            points[i] = ResolvedCoordinateFrame.FeetToMetres(currentTransform.OfPoint(coords[i]));
        }

        IReadOnlyList<Point3D> simplified = CurveSimplifier.DownsamplePolyline(points, GetElementGeometryTool.MaxTessellationPoints);
        curves.Add(new CurveSummary(CurveKinds.Polyline, Points: simplified));
    }

    private static CurveSummary? SimplifyCurve(Curve curve, Transform currentTransform)
    {
        if (curve is Line line)
        {
            if (!line.IsBound)
            {
                return null;
            }

            Point3D start = ResolvedCoordinateFrame.FeetToRoundedMetres(currentTransform.OfPoint(line.GetEndPoint(0)));
            Point3D end = ResolvedCoordinateFrame.FeetToRoundedMetres(currentTransform.OfPoint(line.GetEndPoint(1)));
            return new CurveSummary(CurveKinds.Line, Points: [start, end]);
        }

        if (curve is Arc arc && currentTransform.IsConformal)
        {
            Point3D center = ResolvedCoordinateFrame.FeetToRoundedMetres(currentTransform.OfPoint(arc.Center));
            double radiusFeet = arc.Radius * Math.Abs(currentTransform.Scale);
            double radius = Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(radiusFeet, UnitTypeId.Meters));

            Point3D start;
            Point3D end;
            if (arc.IsBound)
            {
                start = ResolvedCoordinateFrame.FeetToRoundedMetres(currentTransform.OfPoint(arc.GetEndPoint(0)));
                end = ResolvedCoordinateFrame.FeetToRoundedMetres(currentTransform.OfPoint(arc.GetEndPoint(1)));
            }
            else
            {
                Point3D p = ResolvedCoordinateFrame.FeetToRoundedMetres(currentTransform.OfPoint(arc.Evaluate(0.0, normalized: false)));
                start = p;
                end = p;
            }

            return new CurveSummary(CurveKinds.Arc, Center: center, Radius: radius, Start: start, End: end);
        }

        if (curve.IsBound)
        {
            IList<XYZ> raw = curve.Tessellate();
            if (raw.Count < 2)
            {
                return null;
            }

            var points = new Point3D[raw.Count];
            for (int i = 0; i < raw.Count; i++)
            {
                points[i] = ResolvedCoordinateFrame.FeetToMetres(currentTransform.OfPoint(raw[i]));
            }

            IReadOnlyList<Point3D> sampled = CurveSimplifier.DownsamplePolyline(points, GetElementGeometryTool.MaxTessellationPoints);
            return new CurveSummary(CurveKinds.Polyline, Points: sampled);
        }

        if (curve.IsCyclic)
        {
            int count = GetElementGeometryTool.MaxTessellationPoints;
            double period = curve.Period;
            var points = new Point3D[count];
            for (int i = 0; i < count; i++)
            {
                double param = period * i / (count - 1.0);
                points[i] = ResolvedCoordinateFrame.FeetToRoundedMetres(currentTransform.OfPoint(curve.Evaluate(param, normalized: false)));
            }

            return new CurveSummary(CurveKinds.Polyline, Points: points);
        }

        return null;
    }

    private static bool IsFinite(XYZ point) =>
        CoordinateFrameTransform.IsFinite(point.X)
        && CoordinateFrameTransform.IsFinite(point.Y)
        && CoordinateFrameTransform.IsFinite(point.Z);
}
