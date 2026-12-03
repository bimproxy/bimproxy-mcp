// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Shared helpers of the structure 2 tools: 3D points, vectors, element lists, type lookup.</summary>
internal static class Structure2Support
{
    /// <summary>Reads a point [x, y, z] in metres (project coordinates, z relative to the project base point) as an internal point.</summary>
    /// <param name="document">Document.</param>
    /// <param name="values">The three values.</param>
    /// <param name="parameterName">JSON parameter name.</param>
    public static XYZ ToInternalPoint(Document document, IReadOnlyList<double> values, string parameterName)
    {
        double[] v = Triple(values, parameterName);
        double baseZ = BasePointZ(document);
        XYZ plan = StructureSupport.ToInternal(document, v[0], v[1], 0);
        return new XYZ(plan.X, plan.Y, WallSupport.MetresToFeet(v[2]) + baseZ);
    }

    /// <summary>Converts an internal point to [x, y, z] in metres (project coordinates, z relative to the project base point).</summary>
    /// <param name="document">Document.</param>
    /// <param name="point">Internal point.</param>
    public static double[] ToMetres(Document document, XYZ point)
    {
        (double x, double y) = StructureSupport.ToProject(document, point);
        return [x, y, WallSupport.FeetToRoundedMetres(point.Z - BasePointZ(document))];
    }

    /// <summary>Reads a vector of three finite numbers.</summary>
    /// <param name="values">The values, or null.</param>
    /// <param name="parameterName">JSON parameter name.</param>
    public static double[] Triple(IReadOnlyList<double>? values, string parameterName)
    {
        if (values is not { Count: 3 } || values.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' must be three finite numbers [x, y, z].",
                "For example [0, 0, 3].");
        }

        return [values[0], values[1], values[2]];
    }

    /// <summary>Reads an optional vector of three numbers, or null.</summary>
    /// <param name="values">The values, or null.</param>
    /// <param name="parameterName">JSON parameter name.</param>
    public static double[]? OptionalTriple(IReadOnlyList<double>? values, string parameterName) =>
        values is null ? null : Triple(values, parameterName);

    /// <summary>Gets the Z of the project base point in internal feet.</summary>
    /// <param name="document">Document.</param>
    public static double BasePointZ(Document document) => BIMproxy.Revit.Documents.LevelReader.GetProjectBaseZ(document);

    /// <summary>Validates a list of element ids.</summary>
    /// <param name="ids">The ids, or null.</param>
    /// <param name="parameterName">JSON parameter name.</param>
    /// <param name="maxCount">Maximum count.</param>
    public static List<long> Ids(IReadOnlyList<long>? ids, string parameterName, int maxCount)
    {
        if (ids is not { Count: > 0 } || ids.Count > maxCount || ids.Any(i => i <= 0))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' needs 1 to " + maxCount.ToString(CultureInfo.InvariantCulture) + " element ids.",
                "Pass 64-bit ElementIds from query_elements.");
        }

        return ids.Distinct().ToList();
    }

    /// <summary>Returns a real bound line or throws.</summary>
    /// <param name="a">Start.</param>
    /// <param name="b">End.</param>
    /// <param name="document">Document, for the short curve tolerance.</param>
    /// <param name="noun">Noun for messages.</param>
    public static Line BoundLine(Document document, XYZ a, XYZ b, string noun)
    {
        // Application.ShortCurveTolerance: since Revit 2014.
        if (a.DistanceTo(b) <= document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The " + noun + " has no length.", "Pass two distinct points.");
        }

        // Line.CreateBound: since Revit 2014.
        return Line.CreateBound(a, b);
    }

    /// <summary>Returns the type element of an id, checking its class.</summary>
    /// <typeparam name="T">Expected element class.</typeparam>
    /// <param name="document">Document.</param>
    /// <param name="id">Requested id, or null for the first by name.</param>
    /// <param name="noun">Noun for messages.</param>
    /// <param name="parameterName">JSON parameter name.</param>
    /// <param name="hint">Hint when none exists.</param>
    public static T ResolveType<T>(Document document, long? id, string noun, string parameterName, string hint)
        where T : ElementType
    {
        if (id is { } given)
        {
            if (given > 0 && document.GetElement(new ElementId(given)) is T found)
            {
                return found;
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' is not a " + noun + " of this document.",
                hint,
                ErrorDetails.Technical((parameterName, given.ToString(CultureInfo.InvariantCulture))));
        }

        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(T)).Cast<T>()
            .OrderBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => RevitElements.ToInt64(t.Id))
            .FirstOrDefault()
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The model has no " + noun + ".", hint);
    }

    /// <summary>Converts an element id to a reference, or null for the invalid id.</summary>
    /// <param name="document">Document.</param>
    /// <param name="id">Element id.</param>
    public static ElementRef? RefOf(Document document, ElementId? id)
    {
        if (id is null || id == ElementId.InvalidElementId || document.GetElement(id) is not { } element)
        {
            return null;
        }

        return RevitElements.ToRef(element);
    }

    /// <summary>Gets the centre of a bounding box.</summary>
    /// <param name="box">The box.</param>
    public static XYZ Centre(BoundingBoxXYZ box) => (box.Min + box.Max) * 0.5;
}
