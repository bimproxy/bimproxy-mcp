// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Geometry;

/// <summary>One validated 2D horizontal wall segment in project metres.</summary>
/// <param name="StartX">Start X coordinate in metres (project frame).</param>
/// <param name="StartY">Start Y coordinate in metres (project frame).</param>
/// <param name="EndX">End X coordinate in metres (project frame).</param>
/// <param name="EndY">End Y coordinate in metres (project frame).</param>
public sealed record WallSegment2D(double StartX, double StartY, double EndX, double EndY)
{
    /// <summary>Gets the Euclidean length of this segment in metres.</summary>
    public double LengthMetres
    {
        get
        {
            double dx = EndX - StartX;
            double dy = EndY - StartY;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }
    }
}

/// <summary>
/// Pure validation and geometry helpers for <c>create_wall</c> and <c>modify_wall</c> (no Revit dependency).
/// </summary>
public static class WallPathBuilder
{
    /// <summary>Default minimum wall segment length in metres (exceeds Revit's ~0.78 mm short-curve tolerance).</summary>
    public const double DefaultMinSegmentLengthMetres = 0.001;

    /// <summary>Distance below which a closed polyline's last point is considered already identical to its first point (metres).</summary>
    public const double ClosedLoopCoincidentToleranceMetres = 1e-6;

    /// <summary>Maximum absolute coordinate or offset magnitude in metres (safely within Revit's 30,000 ft bound).</summary>
    public const double MaxMagnitudeMetres = 9000.0;

    /// <summary>
    /// Validates <paramref name="points"/> (2 to 200 <c>[x, y]</c> pairs in metres) and builds the ordered list of
    /// consecutive wall segments, closing the loop back to the first point when <paramref name="closed"/> is true.
    /// </summary>
    /// <param name="points">Input polyline vertices in project metres.</param>
    /// <param name="closed">When true, closes the polyline back to the first point.</param>
    /// <param name="minSegmentLengthMetres">Minimum allowed segment length in metres (at least <see cref="DefaultMinSegmentLengthMetres"/>).</param>
    /// <returns>The validated wall segments.</returns>
    public static IReadOnlyList<WallSegment2D> BuildSegments(
        IReadOnlyList<IReadOnlyList<double>>? points,
        bool closed,
        double minSegmentLengthMetres = DefaultMinSegmentLengthMetres)
    {
        double effectiveMinLength = Math.Max(DefaultMinSegmentLengthMetres, minSegmentLengthMetres);

        if (points is null || points.Count < CreateWallTool.MinOpenPoints)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'points' must contain between 2 and 200 [x, y] coordinate pairs in metres.",
                "Pass at least 2 points for an open polyline (or at least 3 distinct points when closed is true).");
        }

        if (points.Count > CreateWallTool.MaxPoints)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'points' accepts at most {0} points per call.", CreateWallTool.MaxPoints),
                "Split the polyline into calls of at most 200 points.");
        }

        var coords = new (double X, double Y)[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            IReadOnlyList<double>? pt = points[i];
            if (pt is null || pt.Count != 2)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "Point at index {0} must be a 2-element [x, y] array in metres.", i),
                    "Provide each point as [x, y] in metres in the project coordinate frame.",
                    ErrorDetails.Technical(("pointIndex", i.ToString(CultureInfo.InvariantCulture))));
            }

            double x = pt[0];
            double y = pt[1];
            if (!CoordinateFrameTransform.IsFinite(x) || !CoordinateFrameTransform.IsFinite(y))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "Point at index {0} contains a non-finite coordinate.", i),
                    "Provide finite numeric coordinates in metres.",
                    ErrorDetails.Technical(("pointIndex", i.ToString(CultureInfo.InvariantCulture))));
            }

            if (Math.Abs(x) > MaxMagnitudeMetres || Math.Abs(y) > MaxMagnitudeMetres)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "Point at index {0} exceeds the supported coordinate range (+/- {1} m).", i, MaxMagnitudeMetres),
                    "Use coordinates in metres relative to the Project Base Point.",
                    ErrorDetails.Technical(("pointIndex", i.ToString(CultureInfo.InvariantCulture))));
            }

            coords[i] = (x, y);
        }

        bool needsClosingEdge = false;
        if (closed)
        {
            double closingDistance = Distance(coords[coords.Length - 1], coords[0]);
            needsClosingEdge = closingDistance > ClosedLoopCoincidentToleranceMetres;
            int expectedSegments = needsClosingEdge ? coords.Length : coords.Length - 1;
            if (expectedSegments < CreateWallTool.MinClosedPoints)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A closed wall loop requires at least 3 distinct vertices.",
                    "Pass at least 3 non-coincident [x, y] points when 'closed' is true, or set 'closed' to false for a single wall.");
            }
        }

        int segmentCount = needsClosingEdge ? coords.Length : coords.Length - 1;
        var segments = new List<WallSegment2D>(segmentCount);
        for (int i = 0; i < coords.Length - 1; i++)
        {
            AddSegmentOrThrow(segments, i, coords[i], coords[i + 1], effectiveMinLength);
        }

        if (needsClosingEdge)
        {
            AddSegmentOrThrow(segments, coords.Length - 1, coords[coords.Length - 1], coords[0], effectiveMinLength);
        }

        return segments;
    }

    /// <summary>Validates and normalizes a raw <c>locationLine</c> value, defaulting to <see cref="WallLocationLines.WallCenterline"/>.</summary>
    /// <param name="rawLocationLine">Raw location line value, or null for default.</param>
    /// <returns>Canonical snake_case location line identifier.</returns>
    public static string ParseLocationLine(string? rawLocationLine)
    {
        if (rawLocationLine is null)
        {
            return WallLocationLines.WallCenterline;
        }

        string trimmed = rawLocationLine.Trim();
        foreach (string candidate in WallLocationLines.All)
        {
            if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Invalid 'locationLine' value.",
            "Use one of: " + string.Join(", ", WallLocationLines.All) + ".",
            ErrorDetails.Technical(("locationLine", rawLocationLine)));
    }

    /// <summary>Validates an unconnected wall height in metres.</summary>
    /// <param name="heightMetres">Height in metres.</param>
    /// <returns>The validated height in metres.</returns>
    public static double ValidateHeight(double heightMetres)
    {
        if (!CoordinateFrameTransform.IsFinite(heightMetres) || heightMetres <= 0.0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'height' must be a finite, strictly positive number in metres.",
                "Pass a positive wall height in metres (for example 3.2), or pass 'topLevelId'.");
        }

        if (heightMetres > MaxMagnitudeMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'height' exceeds the maximum supported wall height ({0} m).", MaxMagnitudeMetres),
                "Pass a wall height in metres within Revit's supported range.");
        }

        return heightMetres;
    }

    /// <summary>Validates a vertical wall offset (base or top) in metres.</summary>
    /// <param name="offsetMetres">Offset in metres.</param>
    /// <param name="parameterName">JSON parameter name (<c>baseOffset</c> or <c>topOffset</c>).</param>
    /// <returns>The validated offset in metres.</returns>
    public static double ValidateOffset(double offsetMetres, string parameterName)
    {
        if (!CoordinateFrameTransform.IsFinite(offsetMetres))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' must be a finite number in metres.",
                "Pass a numeric offset in metres (for example 0 or -0.2).");
        }

        if (Math.Abs(offsetMetres) > MaxMagnitudeMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'{0}' exceeds the supported offset range (+/- {1} m).", parameterName, MaxMagnitudeMetres),
                "Pass an offset in metres within Revit's supported range.");
        }

        return offsetMetres;
    }

    /// <summary>Validates and deduplicates the target wall id list for <c>modify_wall</c>.</summary>
    /// <param name="ids">Raw element id list.</param>
    /// <returns>Deduplicated positive ids in request order.</returns>
    public static IReadOnlyList<long> ValidateWallIds(IReadOnlyList<long>? ids)
    {
        if (ids is null || ids.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' must contain at least 1 wall element id.",
                "Pass 1 to 500 wall ids in 'ids'.");
        }

        if (ids.Count > ModifyWallTool.MaxIds)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'ids' accepts at most {0} element ids per call.", ModifyWallTool.MaxIds),
                "Split the modification into calls of at most 500 ids.");
        }

        var unique = new List<long>(ids.Count);
        var seen = new HashSet<long>();
        foreach (long id in ids)
        {
            if (id <= 0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Every element id in 'ids' must be a positive 64-bit integer.",
                    "Pass valid ElementId values returned by read tools or create_wall.");
            }

            if (seen.Add(id))
            {
                unique.Add(id);
            }
        }

        return unique;
    }

    private static void AddSegmentOrThrow(
        List<WallSegment2D> segments,
        int segmentIndex,
        (double X, double Y) start,
        (double X, double Y) end,
        double minLengthMetres)
    {
        double length = Distance(start, end);
        if (length < minLengthMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Segment {0} is too short ({1:0.####} m; minimum {2:0.####} m).",
                    segmentIndex,
                    length,
                    minLengthMetres),
                "Remove duplicate or near-coincident consecutive points in 'points'.",
                ErrorDetails.Technical(("segmentIndex", segmentIndex.ToString(CultureInfo.InvariantCulture))));
        }

        segments.Add(new WallSegment2D(start.X, start.Y, end.X, end.Y));
    }

    private static double Distance((double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
