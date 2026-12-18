// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Tools.Walls;

namespace BIMproxy.Core.Geometry;

/// <summary>Layout of one direction of a curtain grid, in the order Revit stores it.</summary>
public enum CurtainLayoutKind
{
    /// <summary>No automatic line.</summary>
    None = 0,

    /// <summary>A line every distance.</summary>
    FixedDistance = 1,

    /// <summary>A number of equal divisions.</summary>
    FixedNumber = 2,

    /// <summary>Equal divisions no wider than a distance.</summary>
    MaximumSpacing = 3,

    /// <summary>Equal divisions no narrower than a distance.</summary>
    MinimumSpacing = 4,
}

/// <summary>A layout and its value: metres, or the number of divisions for <see cref="CurtainLayoutKind.FixedNumber"/>.</summary>
public readonly record struct CurtainLayoutSpec(CurtainLayoutKind Kind, double Value)
{
    /// <summary>Gets the layout with no automatic line.</summary>
    public static CurtainLayoutSpec NoLines => new(CurtainLayoutKind.None, 0.0);

    /// <summary>Gets a value indicating whether the value is a distance in metres.</summary>
    public bool IsDistance => Kind is CurtainLayoutKind.FixedDistance or CurtainLayoutKind.MaximumSpacing or CurtainLayoutKind.MinimumSpacing;

    /// <summary>Tells whether two layouts are the same, a distance to a tenth of a millimetre.</summary>
    public bool SameAs(CurtainLayoutSpec other) =>
        Kind == other.Kind
        && (Kind == CurtainLayoutKind.None || Math.Abs(Value - other.Value) <= (IsDistance ? 0.0001 : 0.5));
}

/// <summary>Why a position cannot take a new grid line.</summary>
public enum CurtainPositionProblem
{
    /// <summary>At the ends of the wall, beyond them, or not a number.</summary>
    OutOfRange,

    /// <summary>On an existing line.</summary>
    OnExistingLine,

    /// <summary>The same position as an earlier one of the request.</summary>
    Duplicate,
}

/// <summary>The first position that cannot take a new line.</summary>
/// <param name="Index">Index in the requested positions</param>
/// <param name="Problem">Why</param>
public sealed record CurtainPositionIssue(int Index, CurtainPositionProblem Problem);

/// <summary>Pure rules of the layouts, grid line positions and type names of curtain walls.</summary>
public static class CurtainGridMath
{
    /// <summary>Two lines closer than this (metres) are the same line.</summary>
    public const double LineToleranceMetres = 0.001;

    /// <summary>Largest spacing in metres.</summary>
    public const double MaxSpacingMetres = 100.0;

    /// <summary>Smallest spacing in metres.</summary>
    public const double MinSpacingMetres = 0.01;

    /// <summary>Largest number of divisions.</summary>
    public const int MaxDivisions = 500;

    private static readonly Regex OwnSuffix = new(@"^(?<root>.*?)(?: \(BIMproxy (?:grid|layout)[^)]*\))+$", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>Parses the layout of <c>set_layout</c>; <paramref name="error"/> says what is wrong.</summary>
    public static bool TryParseLayout(string? layout, double? value, out CurtainLayoutSpec spec, out string? error)
    {
        spec = CurtainLayoutSpec.NoLines;
        error = null;
        switch (layout)
        {
            case CurtainLayouts.None:
                if (value is not null)
                {
                    error = "'value' does not apply to the layout 'none'.";
                    return false;
                }

                return true;
            case CurtainLayouts.FixedNumber:
                if (value is not { } count || double.IsNaN(count) || count < 1 || count > MaxDivisions || Math.Abs(count - Math.Round(count)) > 1e-9)
                {
                    error = "'value' must be a whole number of divisions from 1 to " + MaxDivisions.ToString(CultureInfo.InvariantCulture) + ".";
                    return false;
                }

                spec = new CurtainLayoutSpec(CurtainLayoutKind.FixedNumber, Math.Round(count));
                return true;
            case CurtainLayouts.FixedDistance:
            case CurtainLayouts.MaximumSpacing:
                if (value is not { } metres || double.IsNaN(metres) || double.IsInfinity(metres) || metres < MinSpacingMetres || metres > MaxSpacingMetres)
                {
                    error = "'value' must be a spacing in metres from 0.01 to 100.";
                    return false;
                }

                spec = new CurtainLayoutSpec(layout == CurtainLayouts.FixedDistance ? CurtainLayoutKind.FixedDistance : CurtainLayoutKind.MaximumSpacing, metres);
                return true;
            default:
                error = "'layout' must be 'none', 'fixed_distance', 'fixed_number' or 'maximum_spacing'.";
                return false;
        }
    }

    /// <summary>Gets the name of a layout kind, as returned by <c>get_curtain_grid</c>.</summary>
    public static string LayoutName(CurtainLayoutKind kind) => kind switch
    {
        CurtainLayoutKind.None => CurtainLayouts.None,
        CurtainLayoutKind.FixedDistance => CurtainLayouts.FixedDistance,
        CurtainLayoutKind.FixedNumber => CurtainLayouts.FixedNumber,
        CurtainLayoutKind.MaximumSpacing => CurtainLayouts.MaximumSpacing,
        CurtainLayoutKind.MinimumSpacing => CurtainLayouts.MinimumSpacing,
        _ => CurtainLayouts.Other,
    };

    /// <summary>Finds the first requested position outside the wall, on an existing line, or repeated; null when all are fine.</summary>
    public static CurtainPositionIssue? FirstPositionIssue(IReadOnlyCollection<double> existing, IReadOnlyList<double> requested, double extentMetres)
    {
        if (existing is null)
        {
            throw new ArgumentNullException(nameof(existing));
        }

        if (requested is null)
        {
            throw new ArgumentNullException(nameof(requested));
        }

        for (int i = 0; i < requested.Count; i++)
        {
            double value = requested[i];
            if (double.IsNaN(value) || double.IsInfinity(value) || value <= LineToleranceMetres || value >= extentMetres - LineToleranceMetres)
            {
                return new CurtainPositionIssue(i, CurtainPositionProblem.OutOfRange);
            }

            foreach (double line in existing)
            {
                if (Math.Abs(line - value) <= LineToleranceMetres)
                {
                    return new CurtainPositionIssue(i, CurtainPositionProblem.OnExistingLine);
                }
            }

            for (int j = 0; j < i; j++)
            {
                if (Math.Abs(requested[j] - value) <= LineToleranceMetres)
                {
                    return new CurtainPositionIssue(i, CurtainPositionProblem.Duplicate);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Gets the positions of a line every <paramref name="spacingMetres"/> from 0, strictly inside the extent (a position at the
    /// far end is left out); null when the spacing is out of range or gives more than <see cref="MaxDivisions"/> lines.
    /// </summary>
    public static IReadOnlyList<double>? SpacedPositions(double spacingMetres, double extentMetres)
    {
        if (double.IsNaN(spacingMetres) || spacingMetres < MinSpacingMetres || spacingMetres > MaxSpacingMetres || double.IsNaN(extentMetres))
        {
            return null;
        }

        var positions = new List<double>();
        for (int k = 1; ; k++)
        {
            // Rounded to the micrometre so that 0.2 * 3 is 0.6.
            double position = Math.Round(k * spacingMetres, 6);
            if (position >= extentMetres - LineToleranceMetres)
            {
                return positions;
            }

            if (positions.Count == MaxDivisions)
            {
                return null;
            }

            positions.Add(position);
        }
    }

    /// <summary>Gets the 0-based row or column of a cell: the number of lines before <paramref name="value"/>.</summary>
    public static int CellIndex(IReadOnlyList<double> sortedLines, double value)
    {
        if (sortedLines is null)
        {
            throw new ArgumentNullException(nameof(sortedLines));
        }

        int index = 0;
        while (index < sortedLines.Count && sortedLines[index] < value)
        {
            index++;
        }

        return index;
    }

    /// <summary>Gets the name of the wall type without the suffix of a copy BIMproxy made.</summary>
    public static string RootTypeName(string name)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        Match match = OwnSuffix.Match(name);
        return match.Success ? match.Groups["root"].Value : name;
    }

    /// <summary>Gets the name of the copy of a wall type that carries the two layouts.</summary>
    public static string LayoutTypeName(string sourceName, CurtainLayoutSpec vertical, CurtainLayoutSpec horizontal) =>
        RootTypeName(sourceName) + " (BIMproxy layout V " + Token(vertical) + " H " + Token(horizontal) + ")";

    private static string Token(CurtainLayoutSpec spec) => spec.Kind switch
    {
        CurtainLayoutKind.None => "none",
        CurtainLayoutKind.FixedNumber => "fn" + Math.Round(spec.Value).ToString(CultureInfo.InvariantCulture),
        CurtainLayoutKind.FixedDistance => "fd" + Millimetres(spec.Value),
        CurtainLayoutKind.MaximumSpacing => "ms" + Millimetres(spec.Value),
        _ => "mn" + Millimetres(spec.Value),
    };

    private static string Millimetres(double metres) => Math.Round(metres * 1000.0).ToString(CultureInfo.InvariantCulture);
}
