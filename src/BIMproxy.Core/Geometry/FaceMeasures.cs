// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Geometry;

/// <summary>Pure arithmetic of <c>get_element_geometry</c> at detail <c>faces</c>: slope, ranking, caps, extents.</summary>
public static class FaceMeasures
{
    /// <summary>Faces under this area, in square metres (1 cm2), are skipped and counted.</summary>
    public const double MinAreaSquareMetres = 1e-4;

    /// <summary>Fewest faces an element keeps when a call asks for many elements.</summary>
    public const int MinFacesPerElement = 5;

    /// <summary>Returns the angle between a plane and the horizontal, from the plane normal (any length, any sense).</summary>
    /// <param name="nx">X of the normal</param>
    /// <param name="ny">Y of the normal</param>
    /// <param name="nz">Z of the normal (up)</param>
    /// <returns>Degrees in [0, 90]: 0 for a horizontal plane (facing up or down), 90 for a vertical one; NaN for a null normal</returns>
    public static double SlopeDegrees(double nx, double ny, double nz)
    {
        double length = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
        if (length <= 0 || double.IsNaN(length) || double.IsInfinity(length))
        {
            return double.NaN;
        }

        double cosine = Math.Min(1.0, Math.Abs(nz) / length);
        return Math.Round(Math.Acos(cosine) * 180.0 / Math.PI, CoordinateFrameTransform.DegreeDecimals);
    }

    /// <summary>Returns the faces to keep per element so that one call stays under its total budget.</summary>
    /// <param name="requested">Faces asked per element</param>
    /// <param name="elementCount">Elements in the call</param>
    /// <param name="callBudget">Faces allowed across the whole call</param>
    /// <returns>The requested number, lowered to share the budget but never under <see cref="MinFacesPerElement"/></returns>
    public static int FacesPerElement(int requested, int elementCount, int callBudget)
    {
        if (elementCount <= 1)
        {
            return requested;
        }

        int share = Math.Max(MinFacesPerElement, callBudget / elementCount);
        return Math.Min(requested, share);
    }

    /// <summary>Keeps the <paramref name="max"/> largest items, largest first; equal areas keep their reading order.</summary>
    /// <typeparam name="T">Item type</typeparam>
    /// <param name="items">Items in reading order</param>
    /// <param name="area">Area of an item</param>
    /// <param name="max">Maximum number of items to keep</param>
    /// <returns>The kept items</returns>
    public static IReadOnlyList<T> LargestFirst<T>(IEnumerable<T> items, Func<T, double> area, int max) =>
        items.OrderByDescending(area).Take(max).ToList();
}

/// <summary>Running lowest and highest elevation of a set of points.</summary>
public struct ElevationRange
{
    /// <summary>Gets a value indicating whether at least one elevation was added.</summary>
    public bool HasValue { get; private set; }

    /// <summary>Gets the lowest elevation added.</summary>
    public double Min { get; private set; }

    /// <summary>Gets the highest elevation added.</summary>
    public double Max { get; private set; }

    /// <summary>Adds an elevation; a non-finite value is ignored.</summary>
    /// <param name="z">Elevation in any unit</param>
    public void Add(double z)
    {
        if (double.IsNaN(z) || double.IsInfinity(z))
        {
            return;
        }

        if (!HasValue)
        {
            Min = z;
            Max = z;
            HasValue = true;
            return;
        }

        Min = Math.Min(Min, z);
        Max = Math.Max(Max, z);
    }

    /// <summary>Adds the range of another set of points.</summary>
    /// <param name="other">The other range</param>
    public void Add(ElevationRange other)
    {
        if (other.HasValue)
        {
            Add(other.Min);
            Add(other.Max);
        }
    }
}
