// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Analysis;

/// <summary>An axis-aligned box with the id of its element, in any consistent length unit.</summary>
public readonly record struct AnalysisBox(long Id, double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
{
    /// <summary>Returns whether two boxes overlap with a strictly positive extent on every axis.</summary>
    public bool Overlaps(AnalysisBox other) =>
        Math.Min(MaxX, other.MaxX) > Math.Max(MinX, other.MinX)
        && Math.Min(MaxY, other.MaxY) > Math.Max(MinY, other.MinY)
        && Math.Min(MaxZ, other.MaxZ) > Math.Max(MinZ, other.MinZ);

    /// <summary>Returns whether the box intersects or touches a sphere.</summary>
    public bool IntersectsSphere(double x, double y, double z, double radius)
    {
        double dx = x - Math.Max(MinX, Math.Min(x, MaxX));
        double dy = y - Math.Max(MinY, Math.Min(y, MaxY));
        double dz = z - Math.Max(MinZ, Math.Min(z, MaxZ));
        return (dx * dx) + (dy * dy) + (dz * dz) <= radius * radius;
    }
}

/// <summary>A pair of element ids to test for a clash.</summary>
public readonly record struct IdPair(long First, long Second);

/// <summary>A counted group: a key (id and name) and the number of elements.</summary>
/// <param name="Id">Id of the group, or null</param>
/// <param name="Name">Name of the group</param>
/// <param name="Count">Number of elements</param>
public sealed record CountRow(long? Id, string Name, int Count);

/// <summary>Pure rules of the <c>analysis</c> toolset: pair enumeration, top lists, argument validation.</summary>
public static class AnalysisRules
{
    /// <summary>Safety margin of the sweep window, so that rounding never drops a candidate (the exact test follows).</summary>
    private const double SweepSlack = 1e-6;

    /// <summary>Default clash tolerance in metres.</summary>
    public const double DefaultToleranceMetres = 0.01;

    /// <summary>Maximum clash tolerance in metres.</summary>
    public const double MaxToleranceMetres = 1.0;

    /// <summary>Lists the pairs of overlapping boxes, each pair once, sorted by ids.</summary>
    /// <param name="first">Boxes of the first set</param>
    /// <param name="second">Boxes of the second set, or null to compare the first set with itself</param>
    /// <param name="maxPairs">Maximum number of pairs returned</param>
    /// <param name="truncated">Set to true when more pairs existed than <paramref name="maxPairs"/></param>
    /// <param name="separateDocuments">
    /// True when the two sets come from different documents (host and link): equal ids are different elements and a pair is
    /// always (first, second)
    /// </param>
    /// <returns>The candidate pairs</returns>
    public static IReadOnlyList<IdPair> FindCandidatePairs(
        IReadOnlyList<AnalysisBox> first,
        IReadOnlyList<AnalysisBox>? second,
        int maxPairs,
        out bool truncated,
        bool separateDocuments = false)
    {
        if (first is null)
        {
            throw new ArgumentNullException(nameof(first));
        }

        truncated = false;
        var result = new List<IdPair>();
        var seen = new HashSet<IdPair>();
        AnalysisBox[] left = first.OrderBy(b => b.Id).ToArray();
        AnalysisBox[] right = second is null ? left : second.OrderBy(b => b.Id).ToArray();
        bool same = second is null;
        bool shared = !separateDocuments;

        // Sweep and prune on X; candidates visited in id order so pairs and truncation match a full comparison.
        int[] byMinX = Enumerable.Range(0, right.Length).OrderBy(i => right[i].MinX).ToArray();
        double[] minXs = byMinX.Select(i => right[i].MinX).ToArray();
        double maxWidth = 0;
        foreach (AnalysisBox box in right)
        {
            maxWidth = Math.Max(maxWidth, box.MaxX - box.MinX);
        }

        var candidates = new List<int>();
        for (int i = 0; i < left.Length; i++)
        {
            candidates.Clear();
            int start = LowerBound(minXs, left[i].MinX - maxWidth - SweepSlack);
            for (int k = start; k < minXs.Length && minXs[k] <= left[i].MaxX; k++)
            {
                int j = byMinX[k];
                if ((same && j <= i) || (shared && left[i].Id == right[j].Id) || !left[i].Overlaps(right[j]))
                {
                    continue;
                }

                candidates.Add(j);
            }

            candidates.Sort();
            foreach (int j in candidates)
            {
                var key = shared
                    ? new IdPair(Math.Min(left[i].Id, right[j].Id), Math.Max(left[i].Id, right[j].Id))
                    : new IdPair(left[i].Id, right[j].Id);
                if (!seen.Add(key))
                {
                    continue;
                }

                if (result.Count >= maxPairs)
                {
                    truncated = true;
                    return result;
                }

                result.Add(new IdPair(left[i].Id, right[j].Id));
            }
        }

        return result;
    }

    private static int LowerBound(double[] sorted, double value)
    {
        int low = 0;
        int high = sorted.Length;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (sorted[middle] < value)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>Counts the keys and returns the largest groups (count descending, then name, then id).</summary>
    public static IReadOnlyList<CountRow> TopCounts(IEnumerable<(long? Id, string Name)> keys, int top)
    {
        if (keys is null)
        {
            throw new ArgumentNullException(nameof(keys));
        }

        return keys
            .GroupBy(k => k)
            .Select(g => new CountRow(g.Key.Id, g.Key.Name, g.Count()))
            .OrderByDescending(r => r.Count)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ThenBy(r => r.Id ?? long.MinValue)
            .Take(top)
            .ToList();
    }

    /// <summary>Returns the largest groups of already counted keys (count descending, then name, then id).</summary>
    public static IReadOnlyList<CountRow> TopCounts(IReadOnlyDictionary<(long? Id, string Name), int> counts, int top)
    {
        if (counts is null)
        {
            throw new ArgumentNullException(nameof(counts));
        }

        return counts
            .Select(pair => new CountRow(pair.Key.Id, pair.Key.Name, pair.Value))
            .OrderByDescending(r => r.Count)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ThenBy(r => r.Id ?? long.MinValue)
            .Take(top)
            .ToList();
    }

    /// <summary>Validates a <c>top</c> argument.</summary>
    /// <param name="top">Requested value, or null for the default</param>
    /// <returns>The value to use</returns>
    public static int ValidateTop(int? top)
    {
        int value = top ?? AnalysisLimits.DefaultTop;
        if (value < 1 || value > AnalysisLimits.MaxTop)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'top' must be between 1 and 500.", "Use a smaller 'top'.");
        }

        return value;
    }

    /// <summary>Validates a clash tolerance.</summary>
    /// <param name="tolerance">Requested tolerance in metres, or null for the default</param>
    /// <returns>The tolerance in metres</returns>
    public static double ValidateTolerance(double? tolerance)
    {
        double value = tolerance ?? DefaultToleranceMetres;
        if (double.IsNaN(value) || value < 0 || value > MaxToleranceMetres)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'tolerance' must be between 0 and 1 metre.", "Use the default (0.01) or a smaller value.");
        }

        return value;
    }

    /// <summary>Validates a point argument.</summary>
    public static (double X, double Y, double Z) ValidatePoint(IReadOnlyList<double>? point, string name)
    {
        if (point is null || point.Count != 3 || point.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'{0}' must be [x, y, z] in metres.", name),
                "Pass three finite numbers: project coordinates in metres.");
        }

        return (point[0], point[1], point[2]);
    }

    /// <summary>Orders family audit rows by the requested sort.</summary>
    public static IReadOnlyList<T> OrderFamilies<T>(
        IEnumerable<T> rows,
        string? sort,
        Func<T, string> name,
        Func<T, int> types,
        Func<T, int> instances,
        Func<T, int> unused)
    {
        if (rows is null)
        {
            throw new ArgumentNullException(nameof(rows));
        }

        IOrderedEnumerable<T> ordered = (sort ?? FamilySorts.Instances) switch
        {
            FamilySorts.Instances => rows.OrderByDescending(instances),
            FamilySorts.Types => rows.OrderByDescending(types),
            FamilySorts.Unused => rows.OrderByDescending(unused),
            FamilySorts.Name => rows.OrderBy(name, StringComparer.Ordinal),
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'sort'.", "Use instances, types, unused or name."),
        };
        return ordered.ThenBy(name, StringComparer.Ordinal).ToList();
    }
}
