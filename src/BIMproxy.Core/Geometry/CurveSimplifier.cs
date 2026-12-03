// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Core.Geometry;

/// <summary>
/// Pure curve simplification helpers: caps tessellated polylines to a bounded number of points while
/// preserving exact start and end endpoints and consistent length rounding.
/// </summary>
public static class CurveSimplifier
{
    /// <summary>
    /// Downsamples <paramref name="points"/> to at most <paramref name="maxPoints"/> points (preserving the first
    /// and last points) and rounds every coordinate with <see cref="CoordinateFrameTransform.RoundPoint"/>.
    /// </summary>
    /// <param name="points">Ordered points in metres.</param>
    /// <param name="maxPoints">Maximum number of points in the output (at least 2).</param>
    /// <returns>Downsampled, rounded points.</returns>
    public static IReadOnlyList<Point3D> DownsamplePolyline(IReadOnlyList<Point3D> points, int maxPoints)
    {
        if (points is null)
        {
            throw new ArgumentNullException(nameof(points));
        }

        if (maxPoints < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPoints), "maxPoints must be at least 2.");
        }

        if (points.Count == 0)
        {
            return [];
        }

        if (points.Count <= maxPoints)
        {
            var copy = new Point3D[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                copy[i] = CoordinateFrameTransform.RoundPoint(points[i]);
            }

            return copy;
        }

        var sampled = new Point3D[maxPoints];
        double step = (points.Count - 1.0) / (maxPoints - 1.0);
        for (int k = 0; k < maxPoints; k++)
        {
            int index = k == maxPoints - 1
                ? points.Count - 1
                : (int)Math.Round(k * step, MidpointRounding.AwayFromZero);
            sampled[k] = CoordinateFrameTransform.RoundPoint(points[index]);
        }

        return sampled;
    }
}
