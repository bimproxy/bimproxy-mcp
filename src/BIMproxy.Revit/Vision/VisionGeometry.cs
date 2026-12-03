// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Revit.Vision;

/// <summary>Geometry helpers of the vision tools: project coordinates, element boxes, 3D orientation, view types.</summary>
public static class VisionGeometry
{
    /// <summary>Prefix of every temporary view name.</summary>
    public const string TemporaryPrefix = "BIMproxy_tmp_";

    /// <summary>Converts metres to Revit internal feet.</summary>
    /// <param name="metres">Length in metres.</param>
    /// <returns>Length in feet.</returns>
    public static double Feet(double metres) => UnitUtils.ConvertToInternalUnits(metres, UnitTypeId.Meters);

    /// <summary>Converts a project point in metres to an internal point in feet.</summary>
    /// <param name="document">Document.</param>
    /// <param name="x">X in metres.</param>
    /// <param name="y">Y in metres.</param>
    /// <param name="z">Z in metres.</param>
    /// <returns>Internal point.</returns>
    public static XYZ ProjectToInternal(Document document, double x, double y, double z) =>
        BasePoint.GetProjectBasePoint(document).Position + new XYZ(Feet(x), Feet(y), Feet(z));

    /// <summary>Converts an internal box (feet) to an axis-aligned box in project coordinates (metres).</summary>
    /// <param name="document">Document.</param>
    /// <param name="min">Internal minimum corner.</param>
    /// <param name="max">Internal maximum corner.</param>
    /// <returns>Rounded project box.</returns>
    public static BoundingBox3D ToProjectBox(Document document, XYZ min, XYZ max)
    {
        XYZ basePoint = BasePoint.GetProjectBasePoint(document).Position;
        return new BoundingBox3D(ToProjectPoint(min - basePoint), ToProjectPoint(max - basePoint));
    }

    /// <summary>Resolves model elements with a bounding box, or throws a structured error listing the bad ids.</summary>
    /// <param name="document">Document.</param>
    /// <param name="ids">Requested ids.</param>
    /// <param name="max">Maximum number of ids.</param>
    /// <returns>The elements, in request order.</returns>
    public static IReadOnlyList<Element> ResolveElements(Document document, IReadOnlyList<long>? ids, int max)
    {
        if (ids is null || ids.Count == 0 || ids.Count > max)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must contain 1 to " + max.ToString(CultureInfo.InvariantCulture) + " element ids.", "Pass element ids returned by query_elements.");
        }

        var elements = new List<Element>();
        var invalid = new List<string>();
        foreach (long id in ids.Distinct())
        {
            Element? element = document.GetElement(new ElementId(id));
            if (element is null || element is ElementType || element.Category is not { CategoryType: CategoryType.Model } || element.get_BoundingBox(null) is null)
            {
                invalid.Add(id.ToString(CultureInfo.InvariantCulture));
                continue;
            }

            elements.Add(element);
        }

        if (invalid.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Some ids are not model elements with geometry in this document.",
                "Remove the ids listed in 'details.invalidIds' (unknown, types, annotations or elements without geometry) and retry.",
                ErrorDetails.Technical(("invalidIds", string.Join(",", invalid))));
        }

        return elements;
    }

    /// <summary>Gets the union of the bounding boxes of elements, in internal feet.</summary>
    /// <param name="elements">Elements with a bounding box.</param>
    /// <param name="margin">Margin in feet added on every side.</param>
    /// <returns>Minimum and maximum corners.</returns>
    public static (XYZ Min, XYZ Max) UnionBox(IEnumerable<Element> elements, double margin)
    {
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        foreach (Element element in elements)
        {
            BoundingBoxXYZ box = element.get_BoundingBox(null);
            minX = Math.Min(minX, box.Min.X);
            minY = Math.Min(minY, box.Min.Y);
            minZ = Math.Min(minZ, box.Min.Z);
            maxX = Math.Max(maxX, box.Max.X);
            maxY = Math.Max(maxY, box.Max.Y);
            maxZ = Math.Max(maxZ, box.Max.Z);
        }

        return (new XYZ(minX - margin, minY - margin, minZ - margin), new XYZ(maxX + margin, maxY + margin, maxZ + margin));
    }

    /// <summary>Validates a direction value.</summary>
    /// <param name="raw">Requested direction, or null.</param>
    /// <returns>The direction.</returns>
    public static string ParseDirection(string? raw)
    {
        string value = raw ?? ViewDirections.SouthWest;
        if (ForwardOf(value) is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'direction' is not a supported value.", "Use southwest, southeast, northwest, northeast, top, south, north, east or west.");
        }

        return value;
    }

    /// <summary>Creates a 3D orientation looking at a box from a direction.</summary>
    /// <param name="direction">Validated direction.</param>
    /// <param name="min">Box minimum (feet).</param>
    /// <param name="max">Box maximum (feet).</param>
    /// <returns>The orientation.</returns>
    public static ViewOrientation3D OrientationFor(string direction, XYZ min, XYZ max)
    {
        XYZ forward = ForwardOf(direction)!.Normalize();
        XYZ centre = (min + max) / 2;
        double distance = Math.Max(min.DistanceTo(max), 1.0) * 2;
        XYZ eye = centre - (forward * distance);
        XYZ up = direction == ViewDirections.Top
            ? XYZ.BasisY
            : forward.CrossProduct(XYZ.BasisZ).Normalize().CrossProduct(forward).Normalize();
        return new ViewOrientation3D(eye, up, forward);
    }

    /// <summary>Finds the first view family type of a family.</summary>
    /// <param name="document">Document.</param>
    /// <param name="family">View family.</param>
    /// <returns>The type id.</returns>
    public static ElementId ViewFamilyTypeOf(Document document, ViewFamily family) =>
        new FilteredElementCollector(document)
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(t => t.ViewFamily == family)?.Id
        ?? throw new BimproxyException(ErrorCodes.ViewNotCapturable, "The model has no view type for this kind of view.", "Tell the user that the model lacks a " + family + " view type.");

    /// <summary>Gives a temporary view its recognisable name.</summary>
    /// <param name="view">The temporary view.</param>
    public static void NameTemporary(View view) => view.Name = TemporaryPrefix + Guid.NewGuid().ToString("N").Remove(12);

    /// <summary>Gives a permanent view a unique name: prefix and the first free number.</summary>
    /// <param name="document">Document.</param>
    /// <param name="view">The permanent view.</param>
    /// <param name="prefix">Name prefix, e.g. "BIMproxy Section".</param>
    public static void NamePermanent(Document document, View view, string prefix)
    {
        var taken = new HashSet<string>(
            new FilteredElementCollector(document).OfClass(typeof(View)).Select(v => v.Name),
            StringComparer.OrdinalIgnoreCase);
        int n = 1;
        while (taken.Contains(prefix + " " + n.ToString(CultureInfo.InvariantCulture)))
        {
            n++;
        }

        view.Name = prefix + " " + n.ToString(CultureInfo.InvariantCulture);
    }

    private static XYZ? ForwardOf(string direction) => direction switch
    {
        ViewDirections.SouthWest => new XYZ(1, 1, -1),
        ViewDirections.SouthEast => new XYZ(-1, 1, -1),
        ViewDirections.NorthWest => new XYZ(1, -1, -1),
        ViewDirections.NorthEast => new XYZ(-1, -1, -1),
        ViewDirections.Top => new XYZ(0, 0, -1),
        ViewDirections.South => new XYZ(0, 1, 0),
        ViewDirections.North => new XYZ(0, -1, 0),
        ViewDirections.East => new XYZ(-1, 0, 0),
        ViewDirections.West => new XYZ(1, 0, 0),
        _ => null,
    };

    private static Point3D ToProjectPoint(XYZ feet) => CoordinateFrameTransform.RoundPoint(new Point3D(
        UnitUtils.ConvertFromInternalUnits(feet.X, UnitTypeId.Meters),
        UnitUtils.ConvertFromInternalUnits(feet.Y, UnitTypeId.Meters),
        UnitUtils.ConvertFromInternalUnits(feet.Z, UnitTypeId.Meters)));
}
