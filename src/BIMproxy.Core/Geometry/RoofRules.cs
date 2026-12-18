// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Geometry;

/// <summary>The slope and overhang one edge of a footprint roof is asked to have.</summary>
/// <param name="Segment">Segment number, 1 being the one from the first point to the second</param>
/// <param name="SlopeDegrees">Slope in degrees, above 0</param>
/// <param name="OverhangMetres">Overhang in metres, or null when none is asked</param>
public sealed record RoofEdgePlan(int Segment, double SlopeDegrees, double? OverhangMetres);

/// <summary>Pure rules of <c>create_roof</c>: which edges slope, the extrusion arguments, the faces read back.</summary>
public static class RoofRules
{
    /// <summary>Most top faces returned.</summary>
    public const int MaxTopFaces = 20;

    /// <summary>Largest gap in degrees between a slope asked and a face read for the slope to count as obtained.</summary>
    public const double SlopeToleranceDegrees = 0.1;

    private const double MaxOverhangMetres = 100;

    /// <summary>Returns the slope as the rise over the run that Revit's <c>SlopeAngle</c> holds.</summary>
    public static double ToRatio(double degrees) => Math.Tan(degrees * Math.PI / 180);

    /// <summary>Returns the angle in degrees of a slope given as a rise over a run.</summary>
    public static double FromRatio(double ratio) => Math.Atan(ratio) * 180 / Math.PI;

    /// <summary>
    /// Reads <c>kind</c>: <c>footprint</c> (default) or <c>extrusion</c>.
    /// </summary>
    /// <returns>True for an extrusion.</returns>
    public static bool IsExtrusion(string? kind)
    {
        if (kind is null || string.Equals(kind, RoofKinds.Footprint, StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(kind, RoofKinds.Extrusion, StringComparison.Ordinal)
            ? true
            : throw Invalid("'kind' must be 'footprint' or 'extrusion'.", "Omit 'kind' for a roof drawn from an outline.");
    }

    /// <summary>
    /// Plans the edges of a footprint roof: the numbers and slopes of the edges that define a slope. With no <paramref name="edges"/>
    /// every edge takes <paramref name="rootSlopeDegrees"/> (none when it is 0 or missing); with them only the named edges slope,
    /// each with its own slope or the root's.
    /// </summary>
    /// <param name="edges">The edges named, or null</param>
    /// <param name="segmentCount">Edges of the outer loop</param>
    /// <param name="rootSlopeDegrees">The slope of the root, or null</param>
    public static IReadOnlyList<RoofEdgePlan> PlanEdges(IReadOnlyList<RoofEdgeInput>? edges, int segmentCount, double? rootSlopeDegrees)
    {
        if (rootSlopeDegrees is { } root && (double.IsNaN(root) || root < 0 || root > RoofLimits.MaxSlopeDegrees))
        {
            throw Invalid("'slopeDegrees' must be between 0 and 70.", "Pass 0 (or omit it) for a flat roof, for example 30 for a pitched roof.");
        }

        if (edges is null)
        {
            return rootSlopeDegrees is > 0
                ? [.. Enumerable.Range(1, segmentCount).Select(s => new RoofEdgePlan(s, rootSlopeDegrees.Value, null))]
                : [];
        }

        if (edges.Count == 0 || edges.Count > RoofLimits.MaxEdges)
        {
            throw Invalid("'edges' needs 1 to 200 items.", "Name the edges that slope: {\"segment\": 1, \"slopeDegrees\": 10}.");
        }

        var plan = new List<RoofEdgePlan>(edges.Count);
        var seen = new HashSet<int>();
        foreach (RoofEdgeInput edge in edges)
        {
            if (edge is null)
            {
                throw Invalid("An item of 'edges' is empty.", "Give each edge as {\"segment\": 1, \"slopeDegrees\": 10}.");
            }

            string number = edge.Segment.ToString(CultureInfo.InvariantCulture);
            if (edge.Segment < 1 || edge.Segment > segmentCount)
            {
                throw Invalid(
                    "'edges' names segment " + number + ", but the outline has " + segmentCount.ToString(CultureInfo.InvariantCulture) + " edge(s).",
                    "Segments are numbered from 1: the first goes from the first point to the second; the last one closes the outline.");
            }

            if (!seen.Add(edge.Segment))
            {
                throw Invalid("'edges' names segment " + number + " twice.", "Give each edge once.");
            }

            double slope = edge.SlopeDegrees ?? rootSlopeDegrees ?? 0;
            if (double.IsNaN(slope) || slope <= 0 || slope > RoofLimits.MaxSlopeDegrees)
            {
                throw Invalid(
                    "The slope of segment " + number + " must be above 0 and at most 70 degrees.",
                    "Give 'slopeDegrees' on the edge (or on the roof as a default); an edge that must not slope is left out of 'edges'.");
            }

            if (edge.Overhang is { } overhang && (double.IsNaN(overhang) || double.IsInfinity(overhang) || Math.Abs(overhang) > MaxOverhangMetres))
            {
                throw Invalid("The overhang of segment " + number + " is not a length within 100 m.", "Give 'overhang' in metres, for example 0.5.");
            }

            plan.Add(new RoofEdgePlan(edge.Segment, slope, edge.Overhang));
        }

        return [.. plan.OrderBy(p => p.Segment)];
    }

    /// <summary>
    /// Checks the arguments that only an extrusion roof takes, and the ones that only a footprint roof takes, for the kind asked.
    /// </summary>
    public static void CheckKindArguments(CreateRoofRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (IsExtrusion(request.Kind))
        {
            string? foreign = request.Outline is not null ? "outline"
                : request.WallIds is not null ? "wallIds"
                : request.Holes is not null ? "holes"
                : request.Edges is not null ? "edges"
                : request.SlopeDegrees is not null ? "slopeDegrees"
                : request.Offset is not null ? "offset"
                : null;
            if (foreign is not null)
            {
                throw Invalid(
                    "'" + foreign + "' goes with a footprint roof, not with kind 'extrusion'.",
                    "An extrusion roof takes 'profile', 'line', 'start' and 'end'; its slopes are those of the profile.");
            }

            if (request.Profile is null || request.Line is null || request.Start is null || request.End is null)
            {
                throw Invalid(
                    "An extrusion roof needs 'profile', 'line', 'start' and 'end'.",
                    "For example {\"kind\": \"extrusion\", \"profile\": [[0,4.5],[6,3.5],[12,4.5]], \"line\": [[24,0],[24,12]], \"start\": 0, \"end\": 16, \"levelId\": 123}.");
            }

            return;
        }

        string? only = request.Profile is not null ? "profile"
            : request.Line is not null ? "line"
            : request.Start is not null ? "start"
            : request.End is not null ? "end"
            : null;
        if (only is not null)
        {
            throw Invalid("'" + only + "' goes with kind 'extrusion'.", "Pass \"kind\": \"extrusion\", or draw the roof from an 'outline'.");
        }

        if (request.Edges is not null && request.WallIds is { Count: > 0 })
        {
            throw Invalid(
                "'edges' goes with an 'outline': the order of the edges of 'wallIds' is not the order of the walls.",
                "Pass the corners as an 'outline' to name an edge, or give 'slopeDegrees' for every edge of 'wallIds'.");
        }
    }

    /// <summary>
    /// Reads the plane of an extrusion roof: the unit direction of the line and the length it spans.
    /// </summary>
    /// <param name="line">Two points <c>[x, y]</c> in metres</param>
    /// <param name="minLengthMetres">Shortest line accepted</param>
    public static (double DirectionX, double DirectionY, double LengthMetres) ReadLine(IReadOnlyList<IReadOnlyList<double>>? line, double minLengthMetres)
    {
        if (line is null || line.Count != 2 || line.Any(p => p is null || p.Count != 2 || p.Any(v => double.IsNaN(v) || double.IsInfinity(v))))
        {
            throw Invalid("'line' must be two points [x, y].", "For example [[24,0],[24,12]]: the profile is drawn in the vertical plane through them.");
        }

        double dx = line[1][0] - line[0][0];
        double dy = line[1][1] - line[0][1];
        double length = Math.Sqrt((dx * dx) + (dy * dy));
        if (length < minLengthMetres)
        {
            throw Invalid("The two points of 'line' are the same point.", "Pass two distinct points.");
        }

        return (dx / length, dy / length, length);
    }

    /// <summary>
    /// Reads the two ends of the extrusion: each is a distance from the plane, positive to the left of the line.
    /// </summary>
    /// <returns>The nearer end and the farther end, in order.</returns>
    public static (double From, double To) ReadExtent(double start, double end, double minLengthMetres)
    {
        if (double.IsNaN(start) || double.IsInfinity(start) || double.IsNaN(end) || double.IsInfinity(end))
        {
            throw Invalid("'start' and 'end' must be finite lengths in metres.", "For example \"start\": 0, \"end\": 16.");
        }

        if (Math.Abs(end - start) < minLengthMetres)
        {
            throw Invalid("'start' and 'end' are the same distance: the roof would have no depth.", "Pass two different distances in metres.");
        }

        return start < end ? (start, end) : (end, start);
    }

    /// <summary>
    /// Returns the top faces among the faces read from a roof: the planar ones that face up, largest first, at most
    /// <see cref="MaxTopFaces"/>.
    /// </summary>
    public static IReadOnlyList<RoofFaceResult> TopFaces(IEnumerable<BIMproxy.Contracts.Tools.Elements.FaceSummary> faces)
    {
        if (faces is null)
        {
            throw new ArgumentNullException(nameof(faces));
        }

        return
        [
            .. faces
                .Where(f => f.Kind == BIMproxy.Contracts.Tools.Elements.FaceKinds.Plane && f.Normal is { Count: 3 } n && n[2] > 1e-6 && f.SlopeDegrees is not null)
                .OrderByDescending(f => f.Area)
                .Take(MaxTopFaces)
                .Select(f => new RoofFaceResult(f.SlopeDegrees!.Value, f.ZMin, f.ZMax, f.Area)),
        ];
    }

    /// <summary>Returns the slopes (degrees) asked that none of the slopes read has, within <see cref="SlopeToleranceDegrees"/>.</summary>
    public static IReadOnlyList<double> SlopesNotObtained(IEnumerable<double> asked, IEnumerable<double> got)
    {
        if (asked is null)
        {
            throw new ArgumentNullException(nameof(asked));
        }

        if (got is null)
        {
            throw new ArgumentNullException(nameof(got));
        }

        List<double> read = got.ToList();
        return
        [
            .. asked
                .Select(a => Math.Round(a, 2))
                .Distinct()
                .Where(a => !read.Any(g => Math.Abs(g - a) <= SlopeToleranceDegrees))
                .OrderBy(a => a),
        ];
    }

    /// <summary>Returns the slope in degrees of a straight profile segment: 0 when level, 90 when vertical.</summary>
    /// <param name="edge">The segment, with <c>X</c> along the line and <c>Y</c> up</param>
    public static double SegmentSlopeDegrees(OutlineEdge edge)
    {
        if (edge is null)
        {
            throw new ArgumentNullException(nameof(edge));
        }

        double run = Math.Abs(edge.End.X - edge.Start.X);
        double rise = Math.Abs(edge.End.Y - edge.Start.Y);
        return Math.Atan2(rise, run) * 180 / Math.PI;
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
