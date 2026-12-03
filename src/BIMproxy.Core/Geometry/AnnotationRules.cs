// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Geometry;

/// <summary>
/// Argument rules of the annotation tools that do not need Revit: tag type and category compatibility, polylines of
/// detail drawings and the orientation of revision clouds.
/// </summary>
public static class AnnotationRules
{
    /// <summary>Maximum number of points of a detail polyline.</summary>
    public const int MaxPolylinePoints = 200;

    private const string KeynoteTags = "OST_KeynoteTags";
    private const string MultiCategoryTags = "OST_MultiCategoryTags";

    /// <summary>
    /// Tells whether a tag type of <paramref name="tagCategory"/> can tag elements of <paramref name="elementCategory"/>
    /// (built-in category names such as <c>OST_Doors</c> and <c>OST_DoorTags</c>). Keynote and multi-category tags suit
    /// every element but rooms and areas, which have their own tags.
    /// </summary>
    /// <param name="elementCategory">Built-in name of the tagged element category.</param>
    /// <param name="tagCategory">Built-in name of the category of the tag type.</param>
    /// <returns>True when the tag type suits the category.</returns>
    public static bool IsTagCategoryFor(string elementCategory, string tagCategory)
    {
        if (string.IsNullOrEmpty(elementCategory) || string.IsNullOrEmpty(tagCategory))
        {
            return false;
        }

        if (IsRoomOrArea(elementCategory))
        {
            return string.Equals(tagCategory, Singular(elementCategory) + "Tags", StringComparison.Ordinal);
        }

        return string.Equals(tagCategory, KeynoteTags, StringComparison.Ordinal)
            || string.Equals(tagCategory, MultiCategoryTags, StringComparison.Ordinal)
            || string.Equals(tagCategory, elementCategory + "Tags", StringComparison.Ordinal)
            || string.Equals(tagCategory, Singular(elementCategory) + "Tags", StringComparison.Ordinal);
    }

    /// <summary>Validates the points of a detail polyline (open, or closed implicitly) and returns them.</summary>
    /// <param name="points">Points <c>[x, y]</c> in metres.</param>
    /// <param name="closed">Whether the last point joins the first one.</param>
    /// <param name="minSegmentMetres">Shortest segment accepted.</param>
    /// <param name="parameterName">JSON parameter name for error messages.</param>
    /// <returns>The points, without a repeated closing point when closed.</returns>
    /// <exception cref="BimproxyException">The points are invalid.</exception>
    public static IReadOnlyList<Point2D> ValidatePolyline(IReadOnlyList<IReadOnlyList<double>>? points, bool closed, double minSegmentMetres, string parameterName = "points")
    {
        if (closed)
        {
            return OutlineValidator.Validate(points, minSegmentMetres, parameterName);
        }

        if (points is null || points.Count < 2)
        {
            throw Invalid(parameterName, "needs at least 2 points", "Pass the vertices in order, for example [[0,0],[5,0],[5,3]].");
        }

        if (points.Count > MaxPolylinePoints)
        {
            throw Invalid(parameterName, "has more than 200 points", "Split the line in several calls.");
        }

        var result = new List<Point2D>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            IReadOnlyList<double>? point = points[i];
            if (point is null || point.Count != 2 || !IsFinite(point[0]) || !IsFinite(point[1]))
            {
                throw Invalid(parameterName, "has a point that is not [x, y] with two finite numbers", "Each point is [x, y] in metres.", i);
            }

            var next = new Point2D(point[0], point[1]);
            if (result.Count > 0 && Distance(result[result.Count - 1], next) < minSegmentMetres)
            {
                throw Invalid(parameterName, "has two consecutive points too close to each other", "Remove duplicate points; every segment must be longer than a few millimetres.", i);
            }

            result.Add(next);
        }

        return result;
    }

    /// <summary>Returns the points of a closed outline in clockwise order (the order a revision cloud needs).</summary>
    /// <param name="points">Closed outline without repeated closing point.</param>
    /// <returns>The same points, reversed when they ran counter-clockwise.</returns>
    public static IReadOnlyList<Point2D> Clockwise(IReadOnlyList<Point2D> points)
    {
        if (points is null)
        {
            throw new ArgumentNullException(nameof(points));
        }

        if (OutlineValidator.SignedArea(points) <= 0)
        {
            return points;
        }

        var reversed = new List<Point2D>(points);
        reversed.Reverse();
        return reversed;
    }

    private static bool IsRoomOrArea(string elementCategory) =>
        string.Equals(elementCategory, "OST_Rooms", StringComparison.Ordinal) || string.Equals(elementCategory, "OST_Areas", StringComparison.Ordinal);

    private static string Singular(string category) =>
        category.EndsWith("s", StringComparison.Ordinal) ? category.Substring(0, category.Length - 1) : category;

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static double Distance(Point2D a, Point2D b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));

    private static BimproxyException Invalid(string parameterName, string problem, string hint, int? index = null) =>
        new(
            ErrorCodes.InvalidArguments,
            "'" + parameterName + "' " + problem + ".",
            hint,
            index is { } i ? ErrorDetails.Technical(("pointIndex", i.ToString(CultureInfo.InvariantCulture))) : null);
}
