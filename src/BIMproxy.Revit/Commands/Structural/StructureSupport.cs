// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Geometry;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Shared helpers of the structure and placement tools: family types, grids, project points.</summary>
internal static class StructureSupport
{
    /// <summary>Resolves a family type of a category, or the first one of the model when <paramref name="typeId"/> is null.</summary>
    /// <param name="document">Document.</param>
    /// <param name="typeId">Requested type id, or null.</param>
    /// <param name="category">Accepted category.</param>
    /// <param name="noun">Noun for messages.</param>
    public static FamilySymbol ResolveSymbol(Document document, long? typeId, BuiltInCategory category, string noun)
    {
        string categoryId = category.ToString();
        if (typeId is { } id)
        {
            if (id > 0
                && document.GetElement(new ElementId(id)) is FamilySymbol given
                && given.Category is { } givenCategory
                && givenCategory.Id == new ElementId(category))
            {
                return given;
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeId' is not a " + noun + " type of this document.",
                "Call list_types with category '" + categoryId + "', or omit 'typeId' for the first one.",
                ErrorDetails.Technical(("typeId", id.ToString(CultureInfo.InvariantCulture))));
        }

        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(FamilySymbol)).OfCategory(category).Cast<FamilySymbol>()
            .OrderBy(s => s.FamilyName, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)
            .FirstOrDefault()
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The model has no " + noun + " type.",
                "Load a " + noun + " family in Revit first.");
    }

    /// <summary>Activates a family type before its first placement (Revit requires it).</summary>
    /// <param name="symbol">The type.</param>
    public static void Activate(FamilySymbol symbol)
    {
        // FamilySymbol.IsActive and Activate: since Revit 2016.
        if (!symbol.IsActive)
        {
            symbol.Activate();
            symbol.Document.Regenerate();
        }
    }

    /// <summary>Resolves a grid with a straight line.</summary>
    /// <param name="document">Document.</param>
    /// <param name="gridId">Grid id.</param>
    /// <param name="parameterName">JSON parameter name.</param>
    public static Line GridLine(Document document, long gridId, string parameterName)
    {
        if (gridId > 0 && document.GetElement(new ElementId(gridId)) is Grid { Curve: Line line })
        {
            return Flat(line);
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "An id of '" + parameterName + "' is not a straight grid.",
            "Call list_grids; arc grids are not supported.",
            ErrorDetails.Technical(("id", gridId.ToString(CultureInfo.InvariantCulture))));
    }

    /// <summary>Returns the intersection of two grid lines at elevation 0 (internal coordinates), or null.</summary>
    /// <param name="a">First line (flat).</param>
    /// <param name="b">Second line (flat).</param>
    public static XYZ? Intersection(Line a, Line b)
    {
        XYZ p = a.GetEndPoint(0);
        XYZ r = a.GetEndPoint(1) - p;
        XYZ q = b.GetEndPoint(0);
        XYZ s = b.GetEndPoint(1) - q;
        double denominator = (r.X * s.Y) - (r.Y * s.X);
        if (Math.Abs(denominator) < 1e-9 * r.GetLength() * s.GetLength())
        {
            return null;
        }

        double t = (((q.X - p.X) * s.Y) - ((q.Y - p.Y) * s.X)) / denominator;
        double u = (((q.X - p.X) * r.Y) - ((q.Y - p.Y) * r.X)) / denominator;
        return t is >= 0 and <= 1 && u is >= 0 and <= 1 ? p + (r * t) : null;
    }

    /// <summary>Converts a project point (metres) to internal coordinates at an elevation.</summary>
    /// <param name="document">Document.</param>
    /// <param name="point">Point.</param>
    /// <param name="elevationFeet">Elevation in internal feet.</param>
    public static XYZ ToInternal(Document document, PlanPoint point, double elevationFeet) =>
        ToInternal(document, point.X, point.Y, elevationFeet);

    /// <summary>Converts project coordinates (metres) to internal coordinates at an elevation.</summary>
    /// <param name="document">Document.</param>
    /// <param name="x">X in metres.</param>
    /// <param name="y">Y in metres.</param>
    /// <param name="elevationFeet">Elevation in internal feet.</param>
    public static XYZ ToInternal(Document document, double x, double y, double elevationFeet)
    {
        if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A point has a coordinate that is not a finite number.", "Pass [x, y] in metres.");
        }

        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        XYZ xy = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(x), WallSupport.MetresToFeet(y), 0));
        return new XYZ(xy.X, xy.Y, elevationFeet);
    }

    /// <summary>Converts an internal point to project coordinates in metres (X, Y).</summary>
    /// <param name="document">Document.</param>
    /// <param name="point">Internal point.</param>
    public static (double X, double Y) ToProject(Document document, XYZ point)
    {
        XYZ project = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.OfPoint(point);
        return (WallSupport.FeetToRoundedMetres(project.X), WallSupport.FeetToRoundedMetres(project.Y));
    }

    /// <summary>Rotates an element around the vertical axis through a point.</summary>
    /// <param name="document">Document.</param>
    /// <param name="element">Element.</param>
    /// <param name="point">Point of the axis.</param>
    /// <param name="degrees">Angle in degrees, counter-clockwise.</param>
    public static void Rotate(Document document, Element element, XYZ point, double degrees)
    {
        if (Math.Abs(degrees) < 1e-9)
        {
            return;
        }

        // ElementTransformUtils.RotateElement: since Revit 2012.
        ElementTransformUtils.RotateElement(document, element.Id, Line.CreateBound(point, point + XYZ.BasisZ), degrees * Math.PI / 180);
    }

    /// <summary>Validates a rotation angle.</summary>
    /// <param name="degrees">Angle, or null.</param>
    public static double Rotation(double? degrees)
    {
        double value = degrees ?? 0;
        if (double.IsNaN(value) || double.IsInfinity(value) || Math.Abs(value) > 360)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'rotationDegrees' must be between -360 and 360.", "For example 90.");
        }

        return value;
    }

    /// <summary>Returns the distinct intersections of every pair of grids.</summary>
    /// <param name="document">Document.</param>
    /// <param name="gridIds">Grid ids.</param>
    public static List<XYZ> GridIntersections(Document document, IReadOnlyList<long> gridIds)
    {
        if (gridIds.Count is < 2 or > 50)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'gridIds' needs 2 to 50 grids.", "Pass the grids from list_grids.");
        }

        List<Line> lines = gridIds.Distinct().Select(id => GridLine(document, id, "gridIds")).ToList();
        double tolerance = WallSupport.MetresToFeet(0.001);
        var points = new List<XYZ>();
        for (int i = 0; i < lines.Count; i++)
        {
            for (int j = i + 1; j < lines.Count; j++)
            {
                if (Intersection(lines[i], lines[j]) is { } point && !points.Any(p => p.DistanceTo(point) < tolerance))
                {
                    points.Add(point);
                }
            }
        }

        if (points.Count == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The grids do not cross each other.", "Pass grids that intersect in plan.");
        }

        return points;
    }

    private static Line Flat(Line line) =>
        Line.CreateBound(
            new XYZ(line.GetEndPoint(0).X, line.GetEndPoint(0).Y, 0),
            new XYZ(line.GetEndPoint(1).X, line.GetEndPoint(1).Y, 0));
}
