// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Analysis;

/// <summary>An element reduced to what <c>RelationshipRules.FindDuplicateGroups</c> compares, in any consistent length unit.</summary>
/// <param name="Id">Element id.</param>
/// <param name="CategoryId">Category id.</param>
/// <param name="TypeId">Type id (0 when the element has none).</param>
/// <param name="IsCurve">True for a line-based element (two end points), false for a point-based one.</param>
/// <param name="X1">X of the point, or of the first end point.</param>
/// <param name="Y1">Y of the point, or of the first end point.</param>
/// <param name="Z1">Z of the point, or of the first end point.</param>
/// <param name="X2">X of the second end point (curves only).</param>
/// <param name="Y2">Y of the second end point (curves only).</param>
/// <param name="Z2">Z of the second end point (curves only).</param>
/// <param name="Rotation">Rotation of a point-based element in radians (0 for curves).</param>
/// <param name="DesignOptionId">Id of the design option of the element (0 for the main model).</param>
/// <param name="CreatedPhaseId">Id of the phase of creation (0 when none).</param>
/// <param name="DemolishedPhaseId">Id of the phase of demolition (0 when none).</param>
/// <param name="Mirrored">True for a mirrored family instance.</param>
public readonly record struct DuplicateCandidate(
    long Id,
    long CategoryId,
    long TypeId,
    bool IsCurve,
    double X1,
    double Y1,
    double Z1,
    double X2,
    double Y2,
    double Z2,
    double Rotation,
    long DesignOptionId = 0,
    long CreatedPhaseId = 0,
    long DemolishedPhaseId = 0,
    bool Mirrored = false);

/// <summary>Pure rules of <c>get_relationships</c>, <c>preview_change_impact</c> and <c>find_duplicates</c>.</summary>
public static class RelationshipRules
{
    /// <summary>Two rotations closer than this (radians, about 0.006 degrees) are the same.</summary>
    public const double RotationTolerance = 1e-4;

    private const double MinCell = 1e-7;

    /// <summary>Default maximum number of element pairs compared by <c>FindDuplicateGroups</c>.</summary>
    public const int DefaultMaxComparisons = 20_000_000;

    /// <summary>Validates the ids of <c>get_relationships</c> and of <c>preview_change_impact</c>.</summary>
    /// <param name="ids">Requested ids.</param>
    /// <param name="max">Maximum number of ids.</param>
    /// <returns>The distinct ids, in request order.</returns>
    public static IReadOnlyList<long> ValidateIds(IReadOnlyList<long>? ids, int max)
    {
        if (ids is null || ids.Count == 0 || ids.Count > max)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' must hold 1 to " + max + " element ids.",
                "Split larger sets into several calls.");
        }

        if (ids.Any(id => id <= 0))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must be positive 64-bit ElementIds.", "Use ids from query_elements.");
        }

        return ids.Distinct().ToList();
    }

    /// <summary>Validates the operation of <c>preview_change_impact</c> and its arguments.</summary>
    /// <param name="operation">The operation.</param>
    /// <param name="typeId">The type id, required by change_type.</param>
    /// <param name="vector">The vector, required by move.</param>
    public static void ValidateImpactArguments(string? operation, long? typeId, IReadOnlyList<double>? vector)
    {
        switch (operation)
        {
            case ImpactOperations.Delete:
                break;
            case ImpactOperations.ChangeType:
                if (typeId is null or <= 0)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is required for change_type.", "Pass the new type id from list_types.");
                }

                break;
            case ImpactOperations.Move:
                if (vector is null || vector.Count is < 2 or > 3 || vector.Any(v => double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > 100_000))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'vector' must be [dx, dy] or [dx, dy, dz] in metres.", "Pass for example vector: [2, 0] to move 2 m along X.");
                }

                if (vector.All(v => Math.Abs(v) < 1e-4))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'vector' is zero.", "Pass a non-zero displacement in metres.");
                }

                break;
            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' must be delete, change_type or move.", "Use one of the three operations.");
        }
    }

    /// <summary>Validates the tolerance of <c>find_duplicates</c>.</summary>
    /// <param name="tolerance">Requested tolerance in metres, or null for the default.</param>
    /// <returns>The tolerance in metres.</returns>
    public static double ValidateDuplicateTolerance(double? tolerance)
    {
        double value = tolerance ?? RelationshipLimits.DefaultDuplicateToleranceMetres;
        if (double.IsNaN(value) || value < 0 || value > RelationshipLimits.MaxDuplicateToleranceMetres)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'tolerance' must be between 0 and 0.1 metre.", "Use the default (0.001, 1 mm) or a smaller value.");
        }

        return value;
    }

    /// <summary>
    /// Groups the candidates that are at the same place: same category, same type, same kind, points within
    /// <paramref name="tolerance"/> and the same rotation, or the same two end points (in either order). Groups are transitive
    /// (a chain of near points is one group).
    /// </summary>
    /// <param name="candidates">The candidates.</param>
    /// <param name="tolerance">Location tolerance, in the unit of the coordinates.</param>
    /// <returns>Groups of at least two ids, each sorted by id, the groups sorted by their first id.</returns>
    public static IReadOnlyList<IReadOnlyList<long>> FindDuplicateGroups(IReadOnlyList<DuplicateCandidate> candidates, double tolerance) =>
        FindDuplicateGroups(candidates, tolerance, DefaultMaxComparisons, CancellationToken.None, out _);

    /// <summary>
    /// Same as the other overload, with a work budget: at most <paramref name="maxComparisons"/> pairs are compared (pairs already in
    /// the same group are skipped and not counted) and <paramref name="cancellationToken"/> is observed between elements.
    /// </summary>
    /// <param name="candidates">The candidates.</param>
    /// <param name="tolerance">Location tolerance, in the unit of the coordinates.</param>
    /// <param name="maxComparisons">Maximum number of pair comparisons.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="capped">Set to true when the budget was spent: the groups found so far are returned.</param>
    /// <returns>Groups of at least two ids, each sorted by id, the groups sorted by their first id.</returns>
    public static IReadOnlyList<IReadOnlyList<long>> FindDuplicateGroups(
        IReadOnlyList<DuplicateCandidate> candidates,
        double tolerance,
        int maxComparisons,
        CancellationToken cancellationToken,
        out bool capped)
    {
        capped = false;
        long comparisons = 0;
        if (candidates is null)
        {
            throw new ArgumentNullException(nameof(candidates));
        }

        var parent = new Dictionary<long, long>();
        long Find(long id)
        {
            while (parent[id] != id)
            {
                parent[id] = parent[parent[id]];
                id = parent[id];
            }

            return id;
        }

        double cell = Math.Max(tolerance, MinCell);
        foreach (var bucket in candidates.GroupBy(c => (c.CategoryId, c.TypeId, c.IsCurve, c.DesignOptionId, c.CreatedPhaseId, c.DemolishedPhaseId, c.Mirrored)))
        {
            var grid = new Dictionary<(long X, long Y, long Z), List<DuplicateCandidate>>();
            foreach (DuplicateCandidate candidate in bucket.OrderBy(c => c.Id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                parent[candidate.Id] = candidate.Id;
                (double ax, double ay, double az) = Anchor(candidate);
                long cx = (long)Math.Floor(ax / cell);
                long cy = (long)Math.Floor(ay / cell);
                long cz = (long)Math.Floor(az / cell);
                for (long dx = -1; dx <= 1; dx++)
                {
                    for (long dy = -1; dy <= 1; dy++)
                    {
                        for (long dz = -1; dz <= 1; dz++)
                        {
                            if (!grid.TryGetValue((cx + dx, cy + dy, cz + dz), out List<DuplicateCandidate>? near))
                            {
                                continue;
                            }

                            foreach (DuplicateCandidate other in near)
                            {
                                if (Find(candidate.Id) == Find(other.Id))
                                {
                                    continue;
                                }

                                if (++comparisons > maxComparisons)
                                {
                                    capped = true;
                                    return Collect(parent.Keys.ToList(), Find);
                                }

                                if (SamePlace(candidate, other, tolerance))
                                {
                                    parent[Find(candidate.Id)] = Find(other.Id);
                                }
                            }
                        }
                    }
                }

                if (!grid.TryGetValue((cx, cy, cz), out List<DuplicateCandidate>? own))
                {
                    own = new List<DuplicateCandidate>();
                    grid[(cx, cy, cz)] = own;
                }

                own.Add(candidate);
            }
        }

        return Collect(parent.Keys.ToList(), Find);
    }

    private static List<IReadOnlyList<long>> Collect(IEnumerable<long> ids, Func<long, long> find) =>
        ids.GroupBy(find)
            .Select(g => (IReadOnlyList<long>)g.OrderBy(id => id).ToList())
            .Where(g => g.Count > 1)
            .OrderBy(g => g[0])
            .ToList();

    private static (double X, double Y, double Z) Anchor(DuplicateCandidate c) =>
        c.IsCurve ? ((c.X1 + c.X2) / 2, (c.Y1 + c.Y2) / 2, (c.Z1 + c.Z2) / 2) : (c.X1, c.Y1, c.Z1);

    private static bool SamePlace(DuplicateCandidate a, DuplicateCandidate b, double tolerance)
    {
        if (a.IsCurve)
        {
            return (Near(a.X1, a.Y1, a.Z1, b.X1, b.Y1, b.Z1, tolerance) && Near(a.X2, a.Y2, a.Z2, b.X2, b.Y2, b.Z2, tolerance))
                || (Near(a.X1, a.Y1, a.Z1, b.X2, b.Y2, b.Z2, tolerance) && Near(a.X2, a.Y2, a.Z2, b.X1, b.Y1, b.Z1, tolerance));
        }

        if (!Near(a.X1, a.Y1, a.Z1, b.X1, b.Y1, b.Z1, tolerance))
        {
            return false;
        }

        double turn = Math.Abs(a.Rotation - b.Rotation) % (2 * Math.PI);
        return Math.Min(turn, (2 * Math.PI) - turn) <= RotationTolerance;
    }

    private static bool Near(double x1, double y1, double z1, double x2, double y2, double z2, double tolerance)
    {
        double dx = x1 - x2;
        double dy = y1 - y2;
        double dz = z1 - z2;
        return (dx * dx) + (dy * dy) + (dz * dz) <= tolerance * tolerance;
    }
}
