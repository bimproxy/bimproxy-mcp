// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Verification;

/// <summary>
/// `wall_end_near_miss`: a free end of a touched straight wall whose axis, extended, meets the body of another wall
/// (its axis widened by half its thickness) after a short gap. An end that already touches a wall body is never reported.
/// </summary>
internal static class WallEndNearMissRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts, RuleBudget budget)
    {
        (List<WallLine> touched, List<WallLine> others) = WallPool.Build(facts);
        var all = new List<WallLine>(touched);
        all.AddRange(others);
        var index = new WallIndex(all);
        var findings = new List<Finding>();
        foreach (WallLine w in touched)
        {
            if (!w.Usable)
            {
                continue;
            }

            if (!w.Wall.JoinedAtStart && !CheckEnd(w, atStart: true, index, budget, findings))
            {
                return findings;
            }

            if (!w.Wall.JoinedAtEnd && !CheckEnd(w, atStart: false, index, budget, findings))
            {
                return findings;
            }
        }

        return findings;
    }

    // Returns false when the budget is spent.
    private static bool CheckEnd(WallLine w, bool atStart, WallIndex index, RuleBudget budget, List<Finding> findings)
    {
        double px = atStart ? w.Wall.StartX : w.Wall.EndX;
        double py = atStart ? w.Wall.StartY : w.Wall.EndY;
        double dx = atStart ? -w.UX : w.UX;
        double dy = atStart ? -w.UY : w.UY;
        double best = double.MaxValue;
        long bestId = 0;
        double reach = VerificationTolerances.NearMissMaxGap + 0.01;
        double ex = px + (dx * reach);
        double ey = py + (dy * reach);
        foreach (WallLine o in index.Near(Math.Min(px, ex), Math.Min(py, ey), Math.Max(px, ex), Math.Max(py, ey)))
        {
            if (o.Wall.Id == w.Wall.Id || !o.Usable || !WallLine.HeightsIntersect(w.Wall, o.Wall))
            {
                continue;
            }

            if (!budget.TryConsume())
            {
                return false;
            }

            if (!RayEntry(px, py, dx, dy, o, out double enter))
            {
                continue;
            }

            if (enter < VerificationTolerances.NearMissMinGap)
            {
                // The end already touches (or sits in) a wall body: it is not free.
                return true;
            }

            if (enter < best)
            {
                best = enter;
                bestId = o.Wall.Id;
            }
        }

        if (bestId != 0 && best <= VerificationTolerances.NearMissMaxGap)
        {
            findings.Add(new Finding([w.Wall.Id, bestId], WallLine.Round(px, py, w.Wall.BaseElevation), Math.Round(best, 4)));
        }

        return true;
    }

    // Entry distance of the ray (px,py)+s*(dx,dy), s >= 0, into the body of wall o (rectangle: axis widened by half the thickness).
    private static bool RayEntry(double px, double py, double dx, double dy, WallLine o, out double enter)
    {
        enter = 0;
        double h = Math.Max(0, o.Wall.Thickness) / 2;
        double ox = px - o.Wall.StartX;
        double oy = py - o.Wall.StartY;
        double a = (ox * o.UX) + (oy * o.UY);
        double b = (-ox * o.UY) + (oy * o.UX);
        double da = (dx * o.UX) + (dy * o.UY);
        double db = (-dx * o.UY) + (dy * o.UX);
        double lo = 0;
        double hi = double.PositiveInfinity;
        if (!Slab(a, da, 0, o.Length, ref lo, ref hi) || !Slab(b, db, -h, h, ref lo, ref hi))
        {
            return false;
        }

        if (lo > hi || hi < 0)
        {
            return false;
        }

        enter = lo;
        return true;
    }

    private static bool Slab(double p, double d, double min, double max, ref double lo, ref double hi)
    {
        const double Eps = 1e-9;
        if (Math.Abs(d) < 1e-12)
        {
            return p >= min - Eps && p <= max + Eps;
        }

        double s1 = (min - p) / d;
        double s2 = (max - p) / d;
        if (s1 > s2)
        {
            (s1, s2) = (s2, s1);
        }

        lo = Math.Max(lo, s1);
        hi = Math.Min(hi, s2);
        return true;
    }
}
