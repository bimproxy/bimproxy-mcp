// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Commands.Analysis;

namespace BIMproxy.Revit.Geometry;

/// <summary>What <see cref="ElementFaceExtractor"/> read from the solids of one element, in metres and degrees.</summary>
/// <param name="Solids">Solids read</param>
/// <param name="Volume">Total volume in cubic metres</param>
/// <param name="ZMin">Lowest elevation of the solid edges, null when there is none</param>
/// <param name="ZMax">Highest elevation of the solid edges, null when there is none</param>
/// <param name="Faces">Largest faces first</param>
/// <param name="FaceCount">Faces counted, set when <paramref name="Faces"/> was cut</param>
/// <param name="SmallFacesSkipped">Faces left out for being under 1 cm2 or without an edge</param>
internal sealed record FaceReading(
    int Solids,
    double Volume,
    double? ZMin,
    double? ZMax,
    IReadOnlyList<FaceSummary> Faces,
    int? FaceCount,
    int SmallFacesSkipped);

/// <summary>
/// Reads the faces and the true elevation extents of the solids of an element at the fine detail level, through the
/// instance transforms and the transform of the requested frame.
/// </summary>
internal static class ElementFaceExtractor
{
    // A cylinder whose two radii differ by more than this fraction is elliptic: reported as "other".
    private const double RadiusTolerance = 1e-4;

    /// <summary>Reads the faces of <paramref name="element"/>; null when it has no solid.</summary>
    public static FaceReading? Read(Element element, ResolvedCoordinateFrame frame, int maxFaces)
    {
        using var options = new Options
        {
            DetailLevel = ViewDetailLevel.Fine,
            ComputeReferences = false,
            IncludeNonVisibleObjects = false,
        };

        List<Solid> solids = AnalysisSupport.GetSolids(element, options);
        if (solids.Count == 0)
        {
            return null;
        }

        Transform toFrame = frame.InternalToFrame;
        double scale = Math.Abs(toFrame.Scale);
        double volumeFeet = 0;
        var solidRange = new ElevationRange();
        var candidates = new List<(Face Face, double AreaFeet)>();
        int skipped = 0;

        foreach (Solid solid in solids)
        {
            volumeFeet += solid.Volume;
            foreach (Edge edge in solid.Edges)
            {
                solidRange.Add(EdgeElevations(edge, toFrame));
            }

            foreach (Face face in solid.Faces)
            {
                double areaFeet = face.Area * scale * scale;
                if (AnalysisSupport.SquareMetres(areaFeet) < FaceMeasures.MinAreaSquareMetres)
                {
                    skipped++;
                    continue;
                }

                candidates.Add((face, areaFeet));
            }
        }

        IReadOnlyList<(Face Face, double AreaFeet)> kept = FaceMeasures.LargestFirst(candidates, static c => c.AreaFeet, maxFaces);
        var faces = new List<FaceSummary>(kept.Count);
        foreach ((Face face, double areaFeet) in kept)
        {
            FaceSummary? summary = Summarize(face, areaFeet, toFrame, scale);
            if (summary is null)
            {
                skipped++;
            }
            else
            {
                faces.Add(summary);
            }
        }

        return new FaceReading(
            solids.Count,
            RevitUnits.ToRoundedCubicMetres(volumeFeet * scale * scale * scale),
            solidRange.HasValue ? RevitUnits.ToRoundedMetres(solidRange.Min) : null,
            solidRange.HasValue ? RevitUnits.ToRoundedMetres(solidRange.Max) : null,
            faces,
            candidates.Count > kept.Count ? candidates.Count : null,
            skipped);
    }

    private static FaceSummary? Summarize(Face face, double areaFeet, Transform toFrame, double scale)
    {
        var range = new ElevationRange();
        foreach (EdgeArray loop in face.EdgeLoops)
        {
            foreach (Edge edge in loop)
            {
                range.Add(EdgeElevations(edge, toFrame));
            }
        }

        if (!range.HasValue)
        {
            return null;
        }

        double area = Round3(UnitUtils.ConvertFromInternalUnits(areaFeet, UnitTypeId.SquareMeters));
        double zMin = Millimetres(range.Min);
        double zMax = Millimetres(range.Max);

        switch (face)
        {
            case PlanarFace plane:
                {
                    XYZ normal = Direction(toFrame, plane.FaceNormal);
                    double slope = FaceMeasures.SlopeDegrees(normal.X, normal.Y, normal.Z);
                    if (double.IsNaN(slope))
                    {
                        return null;
                    }

                    return new FaceSummary(
                        FaceKinds.Plane,
                        area,
                        zMin,
                        zMax,
                        Origin: Metres(toFrame.OfPoint(plane.Origin)),
                        Normal: Unit(normal),
                        SlopeDegrees: slope);
                }

            case CylindricalFace cylinder:
                {
                    double radius = cylinder.get_Radius(0).GetLength();
                    double radius2 = cylinder.get_Radius(1).GetLength();
                    if (Math.Abs(radius - radius2) > RadiusTolerance * Math.Max(radius, radius2))
                    {
                        return new FaceSummary(FaceKinds.Other, area, zMin, zMax);
                    }

                    return new FaceSummary(
                        FaceKinds.Cylinder,
                        area,
                        zMin,
                        zMax,
                        AxisOrigin: Metres(toFrame.OfPoint(cylinder.Origin)),
                        AxisDirection: Unit(Direction(toFrame, cylinder.Axis)),
                        Radius: Millimetres(radius * scale));
                }

            case ConicalFace cone:
                return new FaceSummary(
                    FaceKinds.Cone,
                    area,
                    zMin,
                    zMax,
                    AxisOrigin: Metres(toFrame.OfPoint(cone.Origin)),
                    AxisDirection: Unit(Direction(toFrame, cone.Axis)));

            default:
                return new FaceSummary(FaceKinds.Other, area, zMin, zMax);
        }
    }

    // Elevations, in the frame and in feet, of the ends of an edge and, for a curved edge, of its tessellation.
    private static ElevationRange EdgeElevations(Edge edge, Transform toFrame)
    {
        var range = new ElevationRange();
        Curve? curve = edge.AsCurve();
        if (curve is null)
        {
            return range;
        }

        if (curve.IsBound)
        {
            range.Add(toFrame.OfPoint(curve.GetEndPoint(0)).Z);
            range.Add(toFrame.OfPoint(curve.GetEndPoint(1)).Z);
        }

        if (curve is not Line)
        {
            foreach (XYZ point in curve.Tessellate())
            {
                range.Add(toFrame.OfPoint(point).Z);
            }
        }

        return range;
    }

    private static XYZ Direction(Transform toFrame, XYZ vector)
    {
        XYZ rotated = toFrame.OfVector(vector);
        return rotated.IsZeroLength() ? rotated : rotated.Normalize();
    }

    private static IReadOnlyList<double> Metres(XYZ pointFeet) =>
    [
        Millimetres(pointFeet.X),
        Millimetres(pointFeet.Y),
        Millimetres(pointFeet.Z),
    ];

    // Faces are rounded to the millimetre (a response carries many of them).
    private static double Millimetres(double feet) => Round3(RevitUnits.ToMetres(feet));

    private static double Round3(double value) => Math.Round(value, 3) + 0.0;

    // Four decimals: the slope is returned apart, with its own precision.
    private static IReadOnlyList<double> Unit(XYZ direction) =>
    [
        Round4(direction.X),
        Round4(direction.Y),
        Round4(direction.Z),
    ];

    // Math.Round(-0.00001, 4) is -0: normalized to 0.
    private static double Round4(double value) => Math.Round(value, 4) + 0.0;
}
