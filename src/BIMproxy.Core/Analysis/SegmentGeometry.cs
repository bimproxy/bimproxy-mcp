// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Analysis;

/// <summary>Closest points between two straight segments, in any consistent length unit.</summary>
public static class SegmentGeometry
{
    private const double Epsilon = 1e-12;

    /// <summary>Returns the closest points of two segments P1-Q1 and P2-Q2 (parallel and degenerate segments included).</summary>
    /// <param name="p1">Start of the first segment.</param>
    /// <param name="q1">End of the first segment.</param>
    /// <param name="p2">Start of the second segment.</param>
    /// <param name="q2">End of the second segment.</param>
    /// <returns>The closest point on each segment and their distance.</returns>
    public static (
        (double X, double Y, double Z) OnFirst,
        (double X, double Y, double Z) OnSecond,
        double Distance) ClosestPoints(
        (double X, double Y, double Z) p1,
        (double X, double Y, double Z) q1,
        (double X, double Y, double Z) p2,
        (double X, double Y, double Z) q2)
    {
        (double X, double Y, double Z) d1 = Sub(q1, p1);
        (double X, double Y, double Z) d2 = Sub(q2, p2);
        (double X, double Y, double Z) r = Sub(p1, p2);
        double a = Dot(d1, d1);
        double e = Dot(d2, d2);
        double f = Dot(d2, r);
        double s;
        double t;
        if (a <= Epsilon && e <= Epsilon)
        {
            s = 0;
            t = 0;
        }
        else if (a <= Epsilon)
        {
            s = 0;
            t = Clamp(f / e);
        }
        else
        {
            double c = Dot(d1, r);
            if (e <= Epsilon)
            {
                t = 0;
                s = Clamp(-c / a);
            }
            else
            {
                double b = Dot(d1, d2);
                double denominator = (a * e) - (b * b);
                s = denominator > Epsilon * a * e ? Clamp(((b * f) - (c * e)) / denominator) : 0;
                t = ((b * s) + f) / e;
                if (t < 0)
                {
                    t = 0;
                    s = Clamp(-c / a);
                }
                else if (t > 1)
                {
                    t = 1;
                    s = Clamp((b - c) / a);
                }
            }
        }

        (double X, double Y, double Z) onFirst = (p1.X + (d1.X * s), p1.Y + (d1.Y * s), p1.Z + (d1.Z * s));
        (double X, double Y, double Z) onSecond = (p2.X + (d2.X * t), p2.Y + (d2.Y * t), p2.Z + (d2.Z * t));
        (double X, double Y, double Z) gap = Sub(onFirst, onSecond);
        return (onFirst, onSecond, Math.Sqrt(Dot(gap, gap)));
    }

    private static (double X, double Y, double Z) Sub((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
        (a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    private static double Dot((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
        (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static double Clamp(double value) => value < 0 ? 0 : value > 1 ? 1 : value;
}
