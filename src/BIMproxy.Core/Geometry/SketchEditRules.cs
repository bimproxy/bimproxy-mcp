// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Geometry;

/// <summary>What <c>edit_sketch</c> redraws: an outline of points, the footprint of a roof, or the profile of a wall.</summary>
public enum SketchEditTarget
{
    /// <summary>A floor or a ceiling: 'outline', 'arcs', 'holes'.</summary>
    Outline,

    /// <summary>A footprint roof: as <see cref="Outline"/>, with 'edges'.</summary>
    FootprintRoof,

    /// <summary>A wall: 'profile'.</summary>
    WallProfile,
}

/// <summary>An edge of a loop for <see cref="SketchEditRules.MatchEdges"/>: any unit, the same for every edge and the tolerance.</summary>
/// <param name="Start">Start of the edge</param>
/// <param name="End">End of the edge</param>
/// <param name="Middle">A point of the edge halfway along it</param>
/// <param name="IsArc">True for an arc</param>
public sealed record EdgeShape(Point2D Start, Point2D End, Point2D Middle, bool IsArc);

/// <summary>For an edge of the new loop: the edge of the old loop it comes from, and whether it did not change.</summary>
/// <param name="OldIndex">Index in the old loop, or null when the edge replaces none</param>
/// <param name="Unchanged">True when the two ends (and the middle of an arc) are the old ones</param>
public readonly record struct EdgeMatch(int? OldIndex, bool Unchanged);

/// <summary>The rules of <c>edit_sketch</c> that need no Revit: arguments, slopes per edge, wall profile, edge matching.</summary>
public static class SketchEditRules
{
    // Largest angle in degrees between two edges that still count as parallel.
    private const double ParallelDegrees = 5;

    /// <summary>Checks which arguments go with the kind of element; throws <c>invalid_arguments</c>.</summary>
    public static void CheckArguments(EditSketchRequest request, SketchEditTarget target)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (target == SketchEditTarget.WallProfile)
        {
            string? foreign = request.Outline is not null ? "outline"
                : request.Arcs is not null ? "arcs"
                : request.Holes is not null ? "holes"
                : request.Edges is not null ? "edges"
                : null;
            if (foreign is not null)
            {
                throw Invalid("'" + foreign + "' goes with a floor, a ceiling or a roof, not with a wall.", "Redraw a wall with 'profile': [[along, up], ...] in metres.");
            }

            if (request.Profile is null)
            {
                throw Invalid("A wall needs a 'profile'.", "For example {\"id\": 123, \"profile\": [[0, 0], [5, 0], [5, 3], [2.5, 4], [0, 3]]}.");
            }

            return;
        }

        if (request.Profile is not null)
        {
            throw Invalid("'profile' goes with a wall.", "Redraw a floor, a ceiling or a roof with 'outline'.");
        }

        if (request.Outline is not { Count: > 0 })
        {
            throw Invalid(
                "'outline' is required: the points [x, y] (m) of the new outer loop.",
                "Read the loops with get_sketch, change them, and pass the whole outline back; for example {\"id\": 123, \"outline\": [[0,0],[10,0],[10,8],[0,8]]}.");
        }

        if (request.Edges is not null && target != SketchEditTarget.FootprintRoof)
        {
            throw Invalid("'edges' (the slope of an edge) goes with a footprint roof.", "Leave 'edges' out for a floor or a ceiling.");
        }
    }

    /// <summary>
    /// Plans the slope of the named edges of a roof: 0 clears the slope of an edge, 1 to 70 sets it. The edges not named are not in
    /// the plan: they keep what they have.
    /// </summary>
    /// <param name="edges">The edges named, or null</param>
    /// <param name="segmentCount">Edges of the new outer loop</param>
    public static IReadOnlyList<RoofEdgePlan> PlanSlopes(IReadOnlyList<RoofEdgeInput>? edges, int segmentCount)
    {
        if (edges is null)
        {
            return [];
        }

        if (edges.Count == 0 || edges.Count > RoofLimits.MaxEdges)
        {
            throw Invalid("'edges' needs 1 to 200 items.", "Name the edges to change: {\"segment\": 1, \"slopeDegrees\": 10}.");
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
                    "'edges' names segment " + number + ", but the new outline has " + segmentCount.ToString(CultureInfo.InvariantCulture) + " edge(s).",
                    "Segments are numbered from 1: the first goes from the first point to the second; the last one closes the outline.");
            }

            if (!seen.Add(edge.Segment))
            {
                throw Invalid("'edges' names segment " + number + " twice.", "Give each edge once.");
            }

            if (edge.SlopeDegrees is not { } slope || double.IsNaN(slope) || slope < 0 || slope > RoofLimits.MaxSlopeDegrees)
            {
                throw Invalid(
                    "The slope of segment " + number + " must be given, between 0 and 70 degrees.",
                    "Give 'slopeDegrees' on each edge; 0 takes the slope off the edge.");
            }

            if (edge.Overhang is not null)
            {
                throw Invalid(
                    "'overhang' is not changed by edit_sketch (segment " + number + ").",
                    "Leave 'overhang' out: an edge that did not change keeps its overhang.");
            }

            plan.Add(new RoofEdgePlan(edge.Segment, slope, null));
        }

        return [.. plan.OrderBy(p => p.Segment)];
    }

    /// <summary>
    /// Reads the profile of a wall: points [along, up] in metres, 3 to 200, along the wall, without crossing and with an area.
    /// Returns them as points (X along, Y up), with the along clamped to the wall within the tolerance.
    /// </summary>
    /// <param name="profile">The points of the request</param>
    /// <param name="wallLengthMetres">Length of the wall</param>
    /// <param name="toleranceMetres">Revit's short curve tolerance in metres</param>
    public static IReadOnlyList<Point2D> ReadWallProfile(IReadOnlyList<PlanPoint>? profile, double wallLengthMetres, double toleranceMetres)
    {
        if (profile is null || profile.Count < 3 || profile.Count > OutlineValidator.MaxPoints)
        {
            throw Invalid("'profile' needs 3 to 200 points [along, up].", "For example [[0, 0], [5, 0], [5, 3], [2.5, 4], [0, 3]].");
        }

        var points = new List<Point2D>(profile.Count);
        foreach (PlanPoint p in profile)
        {
            if (p is null || double.IsNaN(p.X) || double.IsInfinity(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.Y) || Math.Abs(p.Y) > 9000)
            {
                throw Invalid("'profile' points must be finite numbers of metres.", "For example [2.5, 4].");
            }

            if (p.X < -toleranceMetres || p.X > wallLengthMetres + toleranceMetres)
            {
                throw Invalid(
                    "A 'profile' point lies outside the wall: 'along' must be between 0 and the wall length.",
                    "The wall is " + wallLengthMetres.ToString("0.###", CultureInfo.InvariantCulture) + " m long; keep 'along' within it.");
            }

            points.Add(new Point2D(Math.Min(Math.Max(p.X, 0.0), wallLengthMetres), p.Y));
        }

        for (int i = 0; i < points.Count; i++)
        {
            Point2D a = points[i];
            Point2D b = points[(i + 1) % points.Count];
            if (Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2)) <= toleranceMetres)
            {
                throw Invalid("Two consecutive 'profile' points are the same.", "Remove the duplicate points.");
            }
        }

        if (OutlineValidator.FindSelfCrossing(points) is { } crossing)
        {
            throw Invalid(
                string.Format(CultureInfo.InvariantCulture, "The profile crosses itself (edge {0} crosses edge {1}).", crossing.First + 1, crossing.Second + 1),
                "Order the points around the outline, without crossing edges.");
        }

        if (Math.Abs(OutlineValidator.SignedArea(points)) < toleranceMetres * toleranceMetres)
        {
            throw Invalid("The profile has no area.", "Pass points that do not all lie on one line.");
        }

        return points;
    }

    /// <summary>
    /// Matches each edge of the new loop to the edge of the old loop it comes from. An edge with the same two ends (within
    /// <paramref name="tolerance"/>) is unchanged. Another is matched to an old edge that no unchanged edge uses: a straight one
    /// to the old edge it extends (collinear), else to the nearest parallel one; an arc to the nearest arc.
    /// </summary>
    /// <param name="oldEdges">Edges of the old outer loop</param>
    /// <param name="newEdges">Edges of the new outer loop, in the same unit</param>
    /// <param name="tolerance">Distance under which two points are the same</param>
    public static IReadOnlyList<EdgeMatch> MatchEdges(IReadOnlyList<EdgeShape> oldEdges, IReadOnlyList<EdgeShape> newEdges, double tolerance)
    {
        if (oldEdges is null)
        {
            throw new ArgumentNullException(nameof(oldEdges));
        }

        if (newEdges is null)
        {
            throw new ArgumentNullException(nameof(newEdges));
        }

        var matches = new EdgeMatch[newEdges.Count];
        var used = new bool[oldEdges.Count];
        var settled = new bool[newEdges.Count];

        for (int i = 0; i < newEdges.Count; i++)
        {
            for (int j = 0; j < oldEdges.Count; j++)
            {
                if (!used[j] && SameEdge(oldEdges[j], newEdges[i], tolerance))
                {
                    matches[i] = new EdgeMatch(j, true);
                    used[j] = true;
                    settled[i] = true;
                    break;
                }
            }
        }

        for (int i = 0; i < newEdges.Count; i++)
        {
            if (settled[i])
            {
                continue;
            }

            int best = -1;
            (int Class, double Distance) bestScore = (int.MaxValue, double.MaxValue);
            for (int j = 0; j < oldEdges.Count; j++)
            {
                if (used[j] || !Replaces(oldEdges[j], newEdges[i], tolerance, out int rank))
                {
                    continue;
                }

                (int, double) score = (rank, Distance(oldEdges[j].Middle, newEdges[i].Middle));
                if (score.CompareTo(bestScore) < 0)
                {
                    best = j;
                    bestScore = score;
                }
            }

            matches[i] = new EdgeMatch(best < 0 ? null : best, false);
            if (best >= 0)
            {
                // One old edge gives its slope to one new edge: a split edge is told by the exact match that remains.
                used[best] = true;
            }
        }

        return matches;
    }

    private static bool SameEdge(EdgeShape old, EdgeShape edge, double tolerance)
    {
        if (old.IsArc != edge.IsArc)
        {
            return false;
        }

        bool forward = Distance(old.Start, edge.Start) <= tolerance && Distance(old.End, edge.End) <= tolerance;
        bool backward = Distance(old.Start, edge.End) <= tolerance && Distance(old.End, edge.Start) <= tolerance;
        return (forward || backward) && (!edge.IsArc || Distance(old.Middle, edge.Middle) <= tolerance);
    }

    // Whether an unchanged-by-no-one old edge can be the one the new edge replaces; rank 0: on the same line, 1: parallel or arc.
    private static bool Replaces(EdgeShape old, EdgeShape edge, double tolerance, out int rank)
    {
        rank = 1;
        if (old.IsArc != edge.IsArc)
        {
            return false;
        }

        if (edge.IsArc)
        {
            return true;
        }

        double ux = old.End.X - old.Start.X;
        double uy = old.End.Y - old.Start.Y;
        double vx = edge.End.X - edge.Start.X;
        double vy = edge.End.Y - edge.Start.Y;
        double lu = Math.Sqrt((ux * ux) + (uy * uy));
        double lv = Math.Sqrt((vx * vx) + (vy * vy));
        if (lu <= 0 || lv <= 0)
        {
            return false;
        }

        double sine = Math.Abs((ux * vy) - (uy * vx)) / (lu * lv);
        if (sine > Math.Sin(ParallelDegrees * Math.PI / 180))
        {
            return false;
        }

        double offLine = Math.Abs((ux * (edge.Middle.Y - old.Start.Y)) - (uy * (edge.Middle.X - old.Start.X))) / lu;
        rank = offLine <= tolerance ? 0 : 1;
        return true;
    }

    private static double Distance(Point2D a, Point2D b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
