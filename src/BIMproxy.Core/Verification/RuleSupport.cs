// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Core.Verification;

/// <summary>One finding of a rule before the report is assembled.</summary>
/// <param name="AllIds">Every element concerned, touched first (cut to five only when the report is built).</param>
/// <param name="At">Point in metres, or null.</param>
/// <param name="Measure">The measure, or null.</param>
/// <param name="Detail">Warning text, or null.</param>
internal sealed record Finding(IReadOnlyList<long> AllIds, IReadOnlyList<double>? At = null, double? Measure = null, ModelText? Detail = null)
{
    public long MinId => AllIds.Count == 0 ? long.MaxValue : AllIds.Min();
}

/// <summary>Comparison budget of one rule: when spent, the rule stops and reports what it found so far.</summary>
internal sealed class RuleBudget
{
    private long _remaining;

    public RuleBudget(long limit) => _remaining = limit;

    public bool Exhausted { get; set; }

    public bool TryConsume()
    {
        if (_remaining <= 0)
        {
            Exhausted = true;
            return false;
        }

        _remaining--;
        return true;
    }

    public long Remaining => _remaining;
}

/// <summary>A straight wall with its unit direction, as the wall rules use it.</summary>
internal readonly struct WallLine
{
    public WallLine(WallFact wall, bool touched)
    {
        Wall = wall;
        Touched = touched;
        double dx = wall.EndX - wall.StartX;
        double dy = wall.EndY - wall.StartY;
        Length = Math.Sqrt((dx * dx) + (dy * dy));
        UX = Length > VerificationTolerances.MinWallLength ? dx / Length : 0;
        UY = Length > VerificationTolerances.MinWallLength ? dy / Length : 0;
    }

    public WallFact Wall { get; }

    public bool Touched { get; }

    public double Length { get; }

    public double UX { get; }

    public double UY { get; }

    /// <summary>Gets a value indicating whether the wall is straight, finite and not of zero length.</summary>
    public bool Usable => Wall.IsStraight && Length > VerificationTolerances.MinWallLength && IsFinite(Wall);

    public static bool HeightsIntersect(WallFact a, WallFact b) =>
        Math.Min(a.TopElevation, b.TopElevation) - Math.Max(a.BaseElevation, b.BaseElevation) > VerificationTolerances.HeightOverlap;

    public static double[] Round(double x, double y, double z) => [Math.Round(x, 4), Math.Round(y, 4), Math.Round(z, 4)];

    private static bool F(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static bool IsFinite(WallFact w) =>
        F(w.StartX) && F(w.StartY) && F(w.EndX) && F(w.EndY)
        && F(w.BaseElevation) && F(w.TopElevation) && F(w.Thickness);
}

internal static class WallPool
{
    /// <summary>Touched walls then the neighbours that are not touched, each id once, in id order inside each part.</summary>
    public static (List<WallLine> Touched, List<WallLine> Others) Build(VerificationFacts facts)
    {
        var touched = new List<WallLine>();
        var seen = new HashSet<long>();
        foreach (WallFact w in facts.TouchedWalls.OrderBy(w => w.Id))
        {
            if (seen.Add(w.Id))
            {
                touched.Add(new WallLine(w, true));
            }
        }

        var others = new List<WallLine>();
        foreach (WallFact w in facts.NeighbourWalls.OrderBy(w => w.Id))
        {
            if (seen.Add(w.Id))
            {
                others.Add(new WallLine(w, false));
            }
        }

        return (touched, others);
    }
}

/// <summary>Uniform grid over the bounding boxes of usable walls: finds the walls near a box without comparing with every wall.</summary>
internal sealed class WallIndex
{
    private const double Cell = 5.0;
    private const int MaxCellsPerWall = 2500;

    private readonly List<WallLine> _walls;
    private readonly Dictionary<(int X, int Y), List<int>> _cells = new();
    private readonly List<int> _large = new();

    public WallIndex(List<WallLine> walls)
    {
        _walls = walls;
        for (int i = 0; i < walls.Count; i++)
        {
            WallLine w = walls[i];
            if (!w.Usable)
            {
                continue;
            }

            (int x0, int x1) = Span(Math.Min(w.Wall.StartX, w.Wall.EndX), Math.Max(w.Wall.StartX, w.Wall.EndX), w.Wall.Thickness);
            (int y0, int y1) = Span(Math.Min(w.Wall.StartY, w.Wall.EndY), Math.Max(w.Wall.StartY, w.Wall.EndY), w.Wall.Thickness);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > MaxCellsPerWall)
            {
                _large.Add(i);
                continue;
            }

            for (int x = x0; x <= x1; x++)
            {
                for (int y = y0; y <= y1; y++)
                {
                    if (!_cells.TryGetValue((x, y), out List<int>? list))
                    {
                        list = new List<int>();
                        _cells[(x, y)] = list;
                    }

                    list.Add(i);
                }
            }
        }
    }

    /// <summary>Gets the usable walls whose cells meet the box, each once, in the order of the list they were built from.</summary>
    public List<WallLine> Near(double minX, double minY, double maxX, double maxY)
    {
        var found = new SortedSet<int>(_large);
        (int x0, int x1) = Span(minX, maxX, 0);
        (int y0, int y1) = Span(minY, maxY, 0);
        if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > MaxCellsPerWall)
        {
            return _walls.Where(w => w.Usable).ToList();
        }

        for (int x = x0; x <= x1; x++)
        {
            for (int y = y0; y <= y1; y++)
            {
                if (_cells.TryGetValue((x, y), out List<int>? list))
                {
                    found.UnionWith(list);
                }
            }
        }

        return found.Select(i => _walls[i]).ToList();
    }

    private static (int Lo, int Hi) Span(double min, double max, double margin)
    {
        double lo = Math.Floor((min - margin) / Cell);
        double hi = Math.Floor((max + margin) / Cell);
        return ((int)Math.Max(int.MinValue / 2, Math.Min(int.MaxValue / 2, lo)), (int)Math.Max(int.MinValue / 2, Math.Min(int.MaxValue / 2, hi)));
    }
}
