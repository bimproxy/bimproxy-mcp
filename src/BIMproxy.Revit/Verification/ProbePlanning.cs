// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace BIMproxy.Revit.Verification;

// Pure planning of the verification probes (ADR 0031 section 5): no Revit API in this file.

/// <summary>Limits of the probes (ADR 0031 section 5, values measured on the Large model). Constants: no user setting.</summary>
internal static class ProbeLimits
{
    /// <summary>Touched elements read at most; above.</summary>
    public const int SampleSize = 500;

    /// <summary>Time budget of the whole reading, milliseconds.</summary>
    public const int TimeBudgetMilliseconds = 150;

    /// <summary>Margin added in plan around the box of a touched element to find its neighbours, metres.</summary>
    public const double NeighbourMarginMetres = 1.0;
}

/// <summary>An axis-aligned box, in any one unit and frame.</summary>
internal readonly record struct ProbeBox(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
{
    /// <summary>Gets a value indicating whether every bound is finite and no minimum exceeds its maximum.</summary>
    public bool IsValid =>
        IsFinite(MinX) && IsFinite(MinY) && IsFinite(MinZ) && IsFinite(MaxX) && IsFinite(MaxY) && IsFinite(MaxZ)
        && MinX <= MaxX && MinY <= MaxY && MinZ <= MaxZ;

    /// <summary>Enlarges the box in plan (X and Y) by a margin on every side; Z is unchanged.</summary>
    public ProbeBox EnlargedInPlan(double margin)
    {
        double m = margin > 0 && IsFinite(margin) ? margin : 0;
        return new ProbeBox(MinX - m, MinY - m, MinZ, MaxX + m, MaxY + m, MaxZ);
    }

    /// <summary>Gets whether two boxes meet; touching boxes meet (as Revit's bounding box intersection filter).</summary>
    public bool Intersects(ProbeBox other) =>
        MinX <= other.MaxX && other.MinX <= MaxX && MinY <= other.MaxY && other.MinY <= MaxY && MinZ <= other.MaxZ && other.MinZ <= MaxZ;

    /// <summary>The smallest box that holds every box.</summary>
    public static ProbeBox? Union(IEnumerable<ProbeBox> boxes)
    {
        ProbeBox? union = null;
        foreach (ProbeBox b in boxes ?? throw new ArgumentNullException(nameof(boxes)))
        {
            union = union is { } u
                ? new ProbeBox(Math.Min(u.MinX, b.MinX), Math.Min(u.MinY, b.MinY), Math.Min(u.MinZ, b.MinZ), Math.Max(u.MaxX, b.MaxX), Math.Max(u.MaxY, b.MaxY), Math.Max(u.MaxZ, b.MaxZ))
                : b;
        }

        return union;
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}

/// <summary>The touched elements to read: the first ones in id order, and how many there were.</summary>
internal sealed record TouchedSample(IReadOnlyList<long> Ids, int Total)
{
    /// <summary>Gets a value indicating whether some touched elements are left out.</summary>
    public bool IsSampled => Ids.Count < Total;

    /// <summary>
    /// Builds the sample: created and modified ids merged, distinct, ascending, cut at the sample size. Deleted elements are
    /// never passed.
    /// </summary>
    public static TouchedSample Create(IEnumerable<long> created, IEnumerable<long> modified, int sampleSize)
    {
        if (created is null)
        {
            throw new ArgumentNullException(nameof(created));
        }

        if (modified is null)
        {
            throw new ArgumentNullException(nameof(modified));
        }

        if (sampleSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleSize), "The sample size must be at least 1.");
        }

        List<long> all = created.Concat(modified).Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
        return new TouchedSample(all.Count > sampleSize ? all.GetRange(0, sampleSize) : all, all.Count);
    }
}

/// <summary>Deadline of one reading, measured from its creation.</summary>
internal sealed class ProbeDeadline
{
    private readonly Func<TimeSpan> _elapsed;

    /// <summary>Initializes a new instance with an external clock (tests).</summary>
    public ProbeDeadline(TimeSpan budget, Func<TimeSpan> elapsed)
    {
        Budget = budget;
        _elapsed = elapsed ?? throw new ArgumentNullException(nameof(elapsed));
    }

    /// <summary>Gets the time budget.</summary>
    public TimeSpan Budget { get; }

    /// <summary>Gets the time elapsed since the start.</summary>
    public TimeSpan Elapsed => _elapsed();

    /// <summary>Gets a value indicating whether the budget is spent.</summary>
    public bool IsPassed => _elapsed() >= Budget;

    /// <summary>Starts a deadline on a stopwatch now.</summary>
    public static ProbeDeadline StartNew(TimeSpan budget)
    {
        var stopwatch = Stopwatch.StartNew();
        return new ProbeDeadline(budget, () => stopwatch.Elapsed);
    }

    /// <summary>Starts a deadline with the product budget, <see cref="ProbeLimits.TimeBudgetMilliseconds"/>.</summary>
    public static ProbeDeadline StartDefault() => StartNew(TimeSpan.FromMilliseconds(ProbeLimits.TimeBudgetMilliseconds));
}
