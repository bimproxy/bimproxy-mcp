// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Naming;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>Shared helpers of the analysis tools: coordinates, solids, element sets.</summary>
internal static class AnalysisSupport
{
    private const double MinSolidVolumeCubicFeet = 1e-9;
    private const int MaxInstanceDepth = 8;

    /// <summary>
    /// Gets the transform from project coordinates (translation of the project base point) to internal coordinates, both in
    /// feet.
    /// </summary>
    public static Transform ProjectToInternal(Document document) =>
        CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;

    /// <summary>Gets the transform from internal coordinates to project coordinates, both in feet.</summary>
    public static Transform InternalToProject(Document document) =>
        CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame;

    /// <summary>Converts a point in metres (project coordinates) to an internal point in feet.</summary>
    public static XYZ ToInternal(Transform projectToInternal, (double X, double Y, double Z) point) =>
        projectToInternal.OfPoint(new XYZ(Feet(point.X), Feet(point.Y), Feet(point.Z)));

    /// <summary>Converts an internal point in feet to [x, y, z] in metres, project coordinates, rounded.</summary>
    public static IReadOnlyList<double> ToProject(Transform internalToProject, XYZ point)
    {
        XYZ p = internalToProject.OfPoint(point);
        return [Metres(p.X), Metres(p.Y), Metres(p.Z)];
    }

    /// <summary>Converts metres to feet.</summary>
    public static double Feet(double metres) => RevitUnits.ToFeet(metres);

    /// <summary>Converts feet to rounded metres.</summary>
    public static double Metres(double feet) => RevitUnits.ToRoundedMetres(feet);

    /// <summary>Converts cubic feet to rounded cubic metres.</summary>
    public static double CubicMetres(double cubicFeet) => RevitUnits.ToRoundedCubicMetres(cubicFeet);

    /// <summary>Converts square feet to rounded square metres.</summary>
    public static double SquareMetres(double squareFeet) => RevitUnits.ToRoundedSquareMetres(squareFeet);

    /// <summary>Creates the geometry options used by every analysis tool.</summary>
    public static Options CreateOptions() => new() { ComputeReferences = false, IncludeNonVisibleObjects = false, DetailLevel = ViewDetailLevel.Medium };

    /// <summary>Gets the non-empty solids of an element, in model coordinates (family instances are transformed).</summary>
    public static List<Solid> GetSolids(Element element, Options options)
    {
        var solids = new List<Solid>();
        GeometryElement? geometry = element.get_Geometry(options);
        if (geometry is not null)
        {
            Collect(geometry, solids, 0);
        }

        return solids;
    }

    /// <summary>Gets the bounding box of an element as an <see cref="AnalysisBox"/> in internal feet.</summary>
    /// <param name="element">Element</param>
    /// <param name="toHost">Transform of the link that holds the element, to give the box in host coordinates; null for the host</param>
    public static AnalysisBox? GetBox(Element element, Transform? toHost = null)
    {
        BoundingBoxXYZ? box = element.get_BoundingBox(null);
        if (box is null)
        {
            return null;
        }

        XYZ min = box.Min;
        XYZ max = box.Max;
        Transform t = toHost is null ? box.Transform : toHost.Multiply(box.Transform);
        if (!t.IsIdentity)
        {
            var corners = new List<XYZ>(8);
            foreach (double x in new[] { min.X, max.X })
            {
                foreach (double y in new[] { min.Y, max.Y })
                {
                    foreach (double z in new[] { min.Z, max.Z })
                    {
                        corners.Add(t.OfPoint(new XYZ(x, y, z)));
                    }
                }
            }

            min = new XYZ(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Min(c => c.Z));
            max = new XYZ(corners.Max(c => c.X), corners.Max(c => c.Y), corners.Max(c => c.Z));
        }

        return new AnalysisBox(RevitElements.ToInt64(element.Id), min.X, min.Y, min.Z, max.X, max.Y, max.Z);
    }

    /// <summary>Resolves a set of elements from ids or categories, sorted by id, never element types.</summary>
    public static List<Element> ResolveSelection(Document document, ElementSelection? selection, string name, CategoryCatalog categories, int maxCount)
    {
        bool hasIds = selection?.Ids is { Count: > 0 };
        bool hasCategories = selection?.Categories is { Count: > 0 };
        if (selection is null || hasIds == hasCategories)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                $"Set '{name}' needs either 'ids' or 'categories'.",
                "Pass the element ids, or the categories (with an optional 'levelId').");
        }

        List<Element> elements;
        if (hasIds)
        {
            if (selection.LevelId is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, $"'levelId' of set '{name}' works with 'categories' only.", "Remove 'levelId', or select by 'categories'.");
            }

            elements = new List<Element>();
            foreach (long id in selection.Ids!.Distinct())
            {
                Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
                if (element is null || element is ElementType)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, $"An id of set '{name}' is not a model element of this document.", "Verify the ids with query_elements.");
                }

                elements.Add(element);
            }
        }
        else
        {
            List<BuiltInCategory> builtIns = selection.Categories!.Distinct().Select(categories.ResolveOrThrow).ToList();
            using var collector = new FilteredElementCollector(document);
            FilteredElementCollector filtered = collector.WherePasses(new ElementMulticategoryFilter(builtIns)).WhereElementIsNotElementType();
            if (selection.LevelId is { } levelId)
            {
                if (document.GetElement(new ElementId(levelId)) is not Level)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, $"'levelId' of set '{name}' is not a level of this document.", "Use an id from list_levels.");
                }

                filtered = filtered.WherePasses(new ElementLevelFilter(new ElementId(levelId)));
            }

            elements = filtered.ToList();
        }

        if (elements.Count > maxCount)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                $"Set '{name}' has {elements.Count} elements; the maximum is {maxCount}.",
                "Narrow the set: one category, one level, or split the ids over several calls.");
        }

        return elements.OrderBy(e => RevitElements.ToInt64(e.Id)).ToList();
    }

    /// <summary>Gets the volume weighted centroid of solids.</summary>
    public static XYZ? Centroid(IEnumerable<Solid> solids)
    {
        double total = 0;
        double x = 0;
        double y = 0;
        double z = 0;
        foreach (Solid solid in solids)
        {
            double volume = solid.Volume;
            XYZ c = solid.ComputeCentroid();
            total += volume;
            x += c.X * volume;
            y += c.Y * volume;
            z += c.Z * volume;
        }

        return total > 0 ? new XYZ(x / total, y / total, z / total) : null;
    }

    private static void Collect(GeometryElement geometry, List<Solid> solids, int depth)
    {
        foreach (GeometryObject geometryObject in geometry)
        {
            if (geometryObject is Solid solid)
            {
                if (solid.Faces.Size > 0 && solid.Volume > MinSolidVolumeCubicFeet)
                {
                    solids.Add(solid);
                }
            }
            else if (geometryObject is GeometryInstance instance && depth < MaxInstanceDepth)
            {
                // GetInstanceGeometry returns the geometry already transformed into model coordinates.
                Collect(instance.GetInstanceGeometry(), solids, depth + 1);
            }
        }
    }
}
