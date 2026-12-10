// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Geometry;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Geometry.References;

/// <summary>One grid of the host model, in project metres.</summary>
/// <param name="Name">Grid name (model text).</param>
/// <param name="IsCurved">True for an arc or a multi-segment grid: not supported by references.</param>
/// <param name="Line">The straight line from the grid start to its end; null when curved.</param>
public sealed record GridEntry(string Name, bool IsCurved, PlanLine? Line);

/// <summary>Why a wall id could not give a location line.</summary>
public enum WallLookup
{
    /// <summary>A wall with a straight location line.</summary>
    Ok = 0,

    /// <summary>No element has this id.</summary>
    NotFound = 1,

    /// <summary>The element is not a wall.</summary>
    NotAWall = 2,

    /// <summary>The wall has a curved or missing location line.</summary>
    NotStraight = 3,
}

/// <summary>The model, as the solver needs it. Every length is in project metres. Implementations read lazily and once.</summary>
public interface IReferenceSource
{
    /// <summary>Gets the grids of the model.</summary>
    /// <returns>The grids.</returns>
    IReadOnlyList<GridEntry> Grids();

    /// <summary>Gets the location line of a wall.</summary>
    /// <param name="elementId">Element id.</param>
    /// <param name="line">The line from the wall start to its end when <see cref="WallLookup.Ok"/>.</param>
    /// <returns>The outcome.</returns>
    WallLookup GetWall(long elementId, out PlanLine line);

    /// <summary>Gets the ends of the straight walls on a level (every level when null).</summary>
    /// <param name="levelId">Level id, or null.</param>
    /// <returns>The wall ends.</returns>
    IReadOnlyList<PlanXY> WallEnds(long? levelId);
}

/// <summary>A resolved reference: the reference with the real grid names, and the point.</summary>
/// <param name="Effective">The reference as matched in the model (real names).</param>
/// <param name="X">X in metres (project frame).</param>
/// <param name="Y">Y in metres (project frame).</param>
public sealed record ResolvedPoint(PointReference Effective, double X, double Y);

/// <summary>Resolves point references against a model, exactly (ADR 0033). A mistake is an error with a hint, never a guess.</summary>
public sealed class PointReferenceSolver
{
    private const int MaxCandidateNames = 10;

    private readonly IReferenceSource _source;
    private readonly Func<string, string> _restoreName;
    private readonly long? _levelId;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="source">The model.</param>
    /// <param name="restoreName">Gives the real text of a name that may hold an alias; throws on an unknown alias.</param>
    /// <param name="levelId">Base level of the request, or null.</param>
    public PointReferenceSolver(IReferenceSource source, Func<string, string> restoreName, long? levelId)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _restoreName = restoreName ?? throw new ArgumentNullException(nameof(restoreName));
        _levelId = levelId;
    }

    /// <summary>Resolves one reference.</summary>
    /// <param name="reference">The reference.</param>
    /// <returns>The point.</returns>
    public ResolvedPoint Resolve(PointReference reference)
    {
        if (reference is null)
        {
            throw new ArgumentNullException(nameof(reference));
        }

        return reference.Kind switch
        {
            PointReferenceKind.GridIntersection => ResolveGrids(reference),
            PointReferenceKind.On => ResolveOn(reference),
            _ => ResolveNear(reference),
        };
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);

    private static void RequireFinite(string name, params double[] values)
    {
        if (values.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
        {
            throw Invalid("'" + name + "' is not a finite number.", "Pass numbers in metres.");
        }
    }

    private ResolvedPoint ResolveGrids(PointReference r)
    {
        GridEntry a = FindGrid(r.GridA!);
        GridEntry b = FindGrid(r.GridB!);
        if (a.IsCurved || b.IsCurved)
        {
            throw Invalid("A curved or multi-segment grid cannot be used in a reference.", "Use [x, y] coordinates, or two straight grids.");
        }

        if (r.HasOffset)
        {
            RequireFinite("offset", r.OffsetX, r.OffsetY);
        }

        LineIntersection? hit = PlanGeometry.IntersectLines(a.Line!.Value, b.Line!.Value);
        if (hit is null)
        {
            throw NotFound("The two grids of the reference do not intersect.", "Choose two grids that cross in plan.", detail: ("pair", a.Name + ", " + b.Name));
        }

        double x = hit.Value.Point.X + r.OffsetX;
        double y = hit.Value.Point.Y + r.OffsetY;
        return new ResolvedPoint(PointReference.GridIntersection(a.Name, b.Name, r.HasOffset ? (r.OffsetX, r.OffsetY) : null), x, y);
    }

    private ResolvedPoint ResolveOn(PointReference r)
    {
        PlanLine line;
        string? gridName = null;
        if (r.OnElementId is { } id)
        {
            switch (_source.GetWall(id, out line))
            {
                case WallLookup.Ok:
                    break;
                case WallLookup.NotFound:
                    throw NotFound("No element has the id " + id.ToString(CultureInfo.InvariantCulture) + ".", "Pass a wall id from query_elements or create_wall, or a grid name.");
                case WallLookup.NotAWall:
                    throw Invalid("The element " + id.ToString(CultureInfo.InvariantCulture) + " is not a wall.", "'on' takes a wall id or a grid name.");
                default:
                    throw Invalid("The wall " + id.ToString(CultureInfo.InvariantCulture) + " has no straight location line.", "Use [x, y] coordinates for a curved wall.");
            }
        }
        else
        {
            GridEntry grid = FindGrid(r.OnGrid!);
            if (grid.IsCurved)
            {
                throw Invalid("A curved or multi-segment grid cannot be used in a reference.", "Use [x, y] coordinates, or a straight grid.");
            }

            line = grid.Line!.Value;
            gridName = grid.Name;
        }

        PlanXY point;
        PointReference effective;
        if (r.At is { } at)
        {
            if (double.IsNaN(at) || at < 0 || at > 1)
            {
                throw Invalid("'at' must be from 0 (start) to 1 (end).", "For a distance in metres use {\"on\": .., \"from\": \"start\", \"distance\": 1.2}.");
            }

            point = PlanGeometry.PointAt(line, at);
            effective = PointReference.OnAt(gridName, r.OnElementId, at);
        }
        else
        {
            double distance = r.Distance.GetValueOrDefault();
            RequireFinite("distance", distance);
            bool fromEnd = string.Equals(r.From, PointReference.FromEnd, StringComparison.Ordinal);
            point = PlanGeometry.PointAtDistance(line, fromEnd, distance)
                ?? throw Invalid(
                    "'distance' is negative or longer than the " + line.Length.ToString("0.###", CultureInfo.InvariantCulture) + " m of the curve.",
                    "Use a distance from 0 to the length, measured from 'start' or 'end'.");
            effective = PointReference.OnFrom(gridName, r.OnElementId, fromEnd ? PointReference.FromEnd : PointReference.FromStart, distance);
        }

        return new ResolvedPoint(effective, point.X, point.Y);
    }

    private ResolvedPoint ResolveNear(PointReference r)
    {
        RequireFinite("near", r.NearX, r.NearY);
        var candidates = new List<PlanXY>(_source.WallEnds(_levelId));
        List<GridEntry> straight = _source.Grids().Where(g => !g.IsCurved && g.Line is not null).ToList();
        for (int i = 0; i < straight.Count; i++)
        {
            for (int j = i + 1; j < straight.Count; j++)
            {
                if (PlanGeometry.IntersectSegments(straight[i].Line!.Value, straight[j].Line!.Value) is { } crossing)
                {
                    candidates.Add(crossing);
                }
            }
        }

        switch (PlanGeometry.Nearest(r.NearX, r.NearY, candidates, PlanGeometry.SnapRadiusMetres, PlanGeometry.TieToleranceMetres, out PlanXY found))
        {
            case NearestOutcome.Found:
                return new ResolvedPoint(r, found.X, found.Y);
            case NearestOutcome.Tie:
                throw Invalid("Two wall ends or grid crossings are equally near the point.", "Give [x, y] coordinates, or a grid reference.");
            default:
                throw NotFound("No wall end or grid crossing within 0.30 m of the point.", "Give [x, y] coordinates, or a grid reference.");
        }
    }

    private GridEntry FindGrid(string sent)
    {
        IReadOnlyList<GridEntry> grids = _source.Grids();
        GridEntry? match = Match(grids, sent);
        if (match is null)
        {
            string restored = _restoreName(sent);
            if (!string.Equals(restored, sent, StringComparison.Ordinal))
            {
                match = Match(grids, restored);
            }
        }

        return match ?? throw NotFound("No grid has the name of the reference.", "Use one of the grid names of 'grids', or list_grids.", grids, ("name", sent));
    }

    private static GridEntry? Match(IReadOnlyList<GridEntry> grids, string name)
    {
        GridEntry? exact = grids.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        List<GridEntry> loose = grids.Where(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return loose.Count switch
        {
            0 => null,
            1 => loose[0],
            _ => throw Invalid("Several grids match '" + name + "' without case.", "Use the exact name."),
        };
    }

    private BimproxyException NotFound(string message, string hint, IReadOnlyList<GridEntry>? listed = null, (string Key, string Value)? detail = null)
    {
        IReadOnlyList<GridEntry> grids = listed ?? _source.Grids();
        string names = string.Join(", ", grids.Select(g => g.Name).Take(MaxCandidateNames));
        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal)
        {
            ["grids"] = new ModelText(names, false, DataClass.Technical),
        };
        if (detail is { } extra)
        {
            details[extra.Key] = new ModelText(extra.Value, false, DataClass.Technical);
        }

        return new BimproxyException(ErrorCodes.ReferenceNotFound, message, hint, details);
    }
}
