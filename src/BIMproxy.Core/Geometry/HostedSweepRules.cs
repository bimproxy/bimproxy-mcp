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

/// <summary>What <c>create_hosted_sweep</c> is placed on.</summary>
public enum HostedSweepHost
{
    /// <summary>A roof (gutter, fascia).</summary>
    Roof,

    /// <summary>A floor (slab edge).</summary>
    Floor,

    /// <summary>A wall (sweep, reveal).</summary>
    Wall,
}

/// <summary>The wall arguments of <c>create_hosted_sweep</c>, checked.</summary>
/// <param name="Vertical">True for a vertical sweep</param>
/// <param name="Metres">Elevation above the wall base, or distance from the wall start (metres)</param>
public sealed record WallSweepPlan(bool Vertical, double Metres);

/// <summary>The outcome of choosing an edge among candidates.</summary>
/// <param name="Index">Index of the candidate chosen, or -1 when none was chosen</param>
/// <param name="Reason">Why nothing was chosen: none within the tolerance, or two at the same distance; null when one was chosen</param>
/// <param name="Closest">Indexes of the closest candidates (three at most), nearest first, for the refusal</param>
public sealed record EdgeChoice(int Index, string? Reason, IReadOnlyList<int> Closest)
{
    /// <summary>Reason: no candidate within the tolerance.</summary>
    public const string NoneWithin = "none_within";

    /// <summary>Reason: two candidates at the same distance.</summary>
    public const string Ambiguous = "ambiguous";
}

/// <summary>Pure rules of <c>create_hosted_sweep</c>: arguments, choice of an edge, runs of edges that follow each other.</summary>
public static class HostedSweepRules
{
    /// <summary>Most closest edges listed in a refusal.</summary>
    public const int MaxListed = 3;

    private const double MaxOffsetMetres = 100;
    private const double MaxWallMetres = 10000;

    /// <summary>Tells what a kind is hosted by; refuses an unknown kind.</summary>
    public static HostedSweepHost HostOf(string? kind) => kind switch
    {
        HostedSweepKinds.Gutter or HostedSweepKinds.Fascia => HostedSweepHost.Roof,
        HostedSweepKinds.SlabEdge => HostedSweepHost.Floor,
        HostedSweepKinds.WallSweep or HostedSweepKinds.Reveal => HostedSweepHost.Wall,
        _ => throw Invalid(
            "'kind' must be gutter, fascia, slab_edge, wall_sweep or reveal.",
            "gutter and fascia go on a roof, slab_edge on a floor, wall_sweep and reveal on a wall."),
    };

    /// <summary>
    /// Checks the arguments that do not need Revit and returns the points named by <c>edges</c> (project metres, one per edge) for a
    /// roof or a floor, or the wall plan for a wall.
    /// </summary>
    /// <param name="request">The request</param>
    /// <param name="points">The <c>near</c> point of each edge; empty for a wall</param>
    /// <returns>The wall plan, or null for a roof or a floor</returns>
    public static WallSweepPlan? Check(CreateHostedSweepRequest request, out IReadOnlyList<double[]> points)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        HostedSweepHost host = HostOf(request.Kind);
        CheckOffsets(request, host);
        if (host == HostedSweepHost.Wall)
        {
            points = [];
            return CheckWall(request);
        }

        if (request.Elevation is not null || request.Distance is not null || request.Vertical is not null)
        {
            throw Invalid("'elevation', 'distance' and 'vertical' are for a wall.", "A roof or a floor takes 'edges': [{\"near\": [x, y, z]}].");
        }

        points = CheckEdges(request.Edges);
        return null;
    }

    /// <summary>
    /// Chooses the candidate closest to the point. Nothing within <paramref name="toleranceMetres"/> is refused, and so are two
    /// candidates whose distances differ by no more than <paramref name="tieMetres"/>.
    /// </summary>
    /// <param name="distancesMetres">Distance of each candidate to the point, in metres</param>
    /// <param name="toleranceMetres">Largest distance accepted</param>
    /// <param name="tieMetres">Largest gap between the two closest for them to be ambiguous</param>
    public static EdgeChoice ChooseEdge(IReadOnlyList<double> distancesMetres, double toleranceMetres, double tieMetres)
    {
        if (distancesMetres is null)
        {
            throw new ArgumentNullException(nameof(distancesMetres));
        }

        int[] order = [.. Enumerable.Range(0, distancesMetres.Count).OrderBy(i => distancesMetres[i]).ThenBy(i => i)];
        int[] closest = [.. order.Take(MaxListed)];
        if (order.Length == 0 || distancesMetres[order[0]] > toleranceMetres)
        {
            return new EdgeChoice(-1, EdgeChoice.NoneWithin, closest);
        }

        if (order.Length > 1 && distancesMetres[order[1]] - distancesMetres[order[0]] <= tieMetres && distancesMetres[order[1]] <= toleranceMetres)
        {
            return new EdgeChoice(-1, EdgeChoice.Ambiguous, closest);
        }

        return new EdgeChoice(order[0], null, closest);
    }

    /// <summary>
    /// Groups edges into runs of edges that follow each other: an edge joins a run when one of its ends is at the end of the run
    /// (within <paramref name="toleranceMetres"/>). Each run lists its edges in order, with the direction each is walked.
    /// </summary>
    /// <param name="ends">Start and end of each edge, [x, y, z] in metres</param>
    /// <param name="toleranceMetres">Largest gap between two ends that meet</param>
    /// <returns>Runs in the order of their first edge; an edge is in one run only</returns>
    public static IReadOnlyList<IReadOnlyList<(int Edge, bool Reversed)>> Runs(IReadOnlyList<(double[] Start, double[] End)> ends, double toleranceMetres)
    {
        if (ends is null)
        {
            throw new ArgumentNullException(nameof(ends));
        }

        var used = new bool[ends.Count];
        var runs = new List<IReadOnlyList<(int Edge, bool Reversed)>>();
        for (int first = 0; first < ends.Count; first++)
        {
            if (used[first])
            {
                continue;
            }

            used[first] = true;
            var run = new LinkedList<(int Edge, bool Reversed)>();
            run.AddLast((first, false));

            // Extend after the tail, then before the head, until no edge meets either.
            while (Extend(ends, used, run, toleranceMetres, atTail: true) || Extend(ends, used, run, toleranceMetres, atTail: false))
            {
            }

            runs.Add([.. run]);
        }

        return runs;
    }

    /// <summary>Measures a chord: the length of the straight line between two points, in metres.</summary>
    public static double Distance(double[] a, double[] b) =>
        Math.Sqrt(((a[0] - b[0]) * (a[0] - b[0])) + ((a[1] - b[1]) * (a[1] - b[1])) + ((a[2] - b[2]) * (a[2] - b[2])));

    private static bool Extend(IReadOnlyList<(double[] Start, double[] End)> ends, bool[] used, LinkedList<(int Edge, bool Reversed)> run, double tolerance, bool atTail)
    {
        (int edge, bool reversed) = atTail ? run.Last!.Value : run.First!.Value;
        double[] open = atTail
            ? (reversed ? ends[edge].Start : ends[edge].End)
            : (reversed ? ends[edge].End : ends[edge].Start);

        for (int i = 0; i < ends.Count; i++)
        {
            if (used[i])
            {
                continue;
            }

            bool startMeets = Distance(ends[i].Start, open) <= tolerance;
            bool endMeets = !startMeets && Distance(ends[i].End, open) <= tolerance;
            if (!startMeets && !endMeets)
            {
                continue;
            }

            used[i] = true;

            // At the tail the edge is walked away from the open end; at the head it is walked towards it.
            bool reversedEdge = atTail ? endMeets : startMeets;
            if (atTail)
            {
                run.AddLast((i, reversedEdge));
            }
            else
            {
                run.AddFirst((i, reversedEdge));
            }

            return true;
        }

        return false;
    }

    private static void CheckOffsets(CreateHostedSweepRequest request, HostedSweepHost host)
    {
        CheckLength(request.HorizontalOffset, "horizontalOffset");
        CheckLength(request.VerticalOffset, "verticalOffset");
        if (request.Angle is { } angle && (double.IsNaN(angle) || double.IsInfinity(angle) || Math.Abs(angle) > 360))
        {
            throw Invalid("'angle' must be a number of degrees between -360 and 360.", "For example 15.");
        }

        if (host == HostedSweepHost.Wall && (request.VerticalOffset is not null || request.Angle is not null))
        {
            throw Invalid(
                "'verticalOffset' and 'angle' are for a roof or a floor.",
                "On a wall, 'elevation' (or 'distance') places the sweep and 'horizontalOffset' moves it from the wall face.");
        }
    }

    private static void CheckLength(double? value, string name)
    {
        if (value is { } metres && (double.IsNaN(metres) || double.IsInfinity(metres) || Math.Abs(metres) > MaxOffsetMetres))
        {
            throw Invalid("'" + name + "' must be a length within 100 m.", "Give metres, for example 0.05.");
        }
    }

    private static WallSweepPlan CheckWall(CreateHostedSweepRequest request)
    {
        if (request.Edges is not null)
        {
            throw Invalid("'edges' is for a roof or a floor.", "A wall takes 'elevation', or 'distance' with 'vertical': true.");
        }

        bool vertical = request.Vertical == true;
        if (vertical)
        {
            if (request.Distance is not { } distance || request.Elevation is not null)
            {
                throw Invalid("A vertical sweep takes 'distance' (from the wall start) and no 'elevation'.", "For example {\"vertical\": true, \"distance\": 2.5}.");
            }

            return new WallSweepPlan(true, CheckWallLength(distance, "distance"));
        }

        if (request.Elevation is not { } elevation || request.Distance is not null)
        {
            throw Invalid("A horizontal sweep takes 'elevation' (above the wall base) and no 'distance'.", "For example {\"elevation\": 1.0}; for a vertical one add \"vertical\": true and 'distance'.");
        }

        return new WallSweepPlan(false, CheckWallLength(elevation, "elevation"));
    }

    private static double CheckWallLength(double value, string name)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0 || value > MaxWallMetres)
        {
            throw Invalid("'" + name + "' must be a length in metres, 0 or more.", "For example 1.0.");
        }

        return value;
    }

    private static List<double[]> CheckEdges(IReadOnlyList<HostedSweepEdgeInput>? edges)
    {
        if (edges is null || edges.Count == 0 || edges.Count > HostedSweepLimits.MaxEdges)
        {
            throw Invalid("'edges' needs 1 to 50 items.", "Name each edge by a point close to it: [{\"near\": [x, y, z]}].");
        }

        var points = new List<double[]>(edges.Count);
        for (int i = 0; i < edges.Count; i++)
        {
            string at = "edges[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            if (edges[i]?.Near is not { Count: 3 } near || near.Any(c => double.IsNaN(c) || double.IsInfinity(c)))
            {
                throw Invalid("'" + at + ".near' must be a point [x, y, z] in project metres.", "For example {\"near\": [24, 0, 4.5]}.");
            }

            points.Add([near[0], near[1], near[2]]);
        }

        return points;
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
