// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Verification;

/// <summary>`off_axis`: a touched straight wall almost, but not exactly, parallel to a grid (directions compared modulo 180 degrees).</summary>
internal static class OffAxisRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts)
    {
        double[] grids = facts.Grids
            .Select(g => (X: g.DirX, Y: g.DirY))
            .Where(g => !double.IsNaN(g.X) && !double.IsNaN(g.Y) && Math.Sqrt((g.X * g.X) + (g.Y * g.Y)) > 1e-9)
            .Select(g => Angle(g.X, g.Y))
            .ToArray();
        var findings = new List<Finding>();
        if (grids.Length == 0)
        {
            return findings;
        }

        foreach (WallLine w in WallPool.Build(facts).Touched)
        {
            if (!w.Usable || w.Length < VerificationTolerances.OffAxisMinLength)
            {
                continue;
            }

            double theta = Angle(w.UX, w.UY);
            double nearest = grids.Min(g => Fold(Math.Abs(theta - g)));
            if (nearest >= VerificationTolerances.OffAxisMinAngle && nearest <= VerificationTolerances.OffAxisMaxAngle)
            {
                double z = w.Wall.BaseElevation;
                findings.Add(new Finding(
                    [w.Wall.Id],
                    WallLine.Round((w.Wall.StartX + w.Wall.EndX) / 2, (w.Wall.StartY + w.Wall.EndY) / 2, z),
                    Math.Round(nearest, 4)));
            }
        }

        return findings;
    }

    private static double Angle(double x, double y)
    {
        double deg = Math.Atan2(y, x) * 180 / Math.PI;
        deg %= 180;
        return deg < 0 ? deg + 180 : deg;
    }

    private static double Fold(double diff)
    {
        diff %= 180;
        return Math.Min(diff, 180 - diff);
    }
}
