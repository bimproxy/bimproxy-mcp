// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Verification;

/// <summary>`overlap`: a touched straight wall is collinear with another wall, along a common length, on intersecting heights.</summary>
internal static class OverlapRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts, RuleBudget budget)
    {
        (List<WallLine> touched, List<WallLine> others) = WallPool.Build(facts);
        var all = new List<WallLine>(touched);
        all.AddRange(others);
        var index = new WallIndex(all);
        var findings = new List<Finding>();
        foreach (WallLine a in touched)
        {
            if (!a.Usable)
            {
                continue;
            }

            double m = VerificationTolerances.OverlapAxisDistance;
            foreach (WallLine b in index.Near(
                Math.Min(a.Wall.StartX, a.Wall.EndX) - m,
                Math.Min(a.Wall.StartY, a.Wall.EndY) - m,
                Math.Max(a.Wall.StartX, a.Wall.EndX) + m,
                Math.Max(a.Wall.StartY, a.Wall.EndY) + m))
            {
                // A pair of touched walls is examined once, from the wall with the smaller id.
                if (b.Wall.Id == a.Wall.Id || (b.Touched && b.Wall.Id < a.Wall.Id))
                {
                    continue;
                }

                if (!budget.TryConsume())
                {
                    return findings;
                }

                if (TryOverlap(a, b, out double common, out double[] at))
                {
                    findings.Add(new Finding([a.Wall.Id, b.Wall.Id], at, Math.Round(common, 4)));
                }
            }
        }

        return findings;
    }

    private static bool TryOverlap(WallLine a, WallLine b, out double common, out double[] at)
    {
        common = 0;
        at = [];
        if (!b.Usable || !WallLine.HeightsIntersect(a.Wall, b.Wall))
        {
            return false;
        }

        double cross = Math.Abs((a.UX * b.UY) - (a.UY * b.UX));
        double angle = Math.Asin(Math.Min(1, cross)) * 180 / Math.PI;
        if (angle > VerificationTolerances.OverlapAngle)
        {
            return false;
        }

        double sx = a.Wall.StartX;
        double sy = a.Wall.StartY;
        double d1 = Math.Abs(((b.Wall.StartX - sx) * a.UY) - ((b.Wall.StartY - sy) * a.UX));
        double d2 = Math.Abs(((b.Wall.EndX - sx) * a.UY) - ((b.Wall.EndY - sy) * a.UX));
        if (d1 > VerificationTolerances.OverlapAxisDistance || d2 > VerificationTolerances.OverlapAxisDistance)
        {
            return false;
        }

        double t1 = ((b.Wall.StartX - sx) * a.UX) + ((b.Wall.StartY - sy) * a.UY);
        double t2 = ((b.Wall.EndX - sx) * a.UX) + ((b.Wall.EndY - sy) * a.UY);
        double lo = Math.Max(0, Math.Min(t1, t2));
        double hi = Math.Min(a.Length, Math.Max(t1, t2));
        common = hi - lo;
        if (common <= VerificationTolerances.OverlapMinCommonLength)
        {
            return false;
        }

        double mid = (lo + hi) / 2;
        at = WallLine.Round(sx + (a.UX * mid), sy + (a.UY * mid), Math.Max(a.Wall.BaseElevation, b.Wall.BaseElevation));
        return true;
    }
}
