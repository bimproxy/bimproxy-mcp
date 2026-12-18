// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Styles;

/// <summary>Checks the lines of a fill pattern and builds the grids of a hatch, without Revit.</summary>
public static class FillPatternRules
{
    /// <summary>Longest pattern name.</summary>
    public const int MaxNameLength = 100;

    /// <summary>Largest number of grids of one pattern.</summary>
    public const int MaxGrids = 50;

    /// <summary>Largest number of dashes and spaces of one grid.</summary>
    public const int MaxSegments = 64;

    // Characters Revit refuses in element names.
    private static readonly char[] ForbiddenInNames = ['\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~'];

    /// <summary>Checks a pattern name and returns it trimmed.</summary>
    public static string ValidateName(string? name, string argument)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength || trimmed.IndexOfAny(ForbiddenInNames) >= 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' must hold 1 to 100 characters, without the characters \\ : { } [ ] | ; < > ? ` ~.",
                "Give the pattern a plain name.");
        }

        return trimmed;
    }

    /// <summary>Builds the grids of a parallel hatch, or of a crosshatch when <paramref name="spacing2"/> is given.</summary>
    public static IReadOnlyList<FillGridSpec> FromHatch(double angle, double spacing, double? spacing2)
    {
        CheckFinite(angle, "angle");
        CheckSpacing(spacing, "spacing");
        var grids = new List<FillGridSpec> { new() { Angle = angle, Offset = spacing } };
        if (spacing2 is { } second)
        {
            CheckSpacing(second, "spacing2");
            grids.Add(new FillGridSpec { Angle = angle + 90, Offset = second });
        }

        return grids;
    }

    /// <summary>Checks custom grids and returns them.</summary>
    public static IReadOnlyList<FillGridSpec> ValidateGrids(IReadOnlyList<FillGridSpec>? grids)
    {
        if (grids is not { Count: > 0 } || grids.Count > MaxGrids)
        {
            throw Invalid("'grids' must hold 1 to 50 grids.", "Pass the lines of the pattern, for example [{\"angle\": 45, \"offset\": 0.003}].");
        }

        for (int i = 0; i < grids.Count; i++)
        {
            FillGridSpec grid = grids[i] ?? throw Invalid("grid " + i.ToString(CultureInfo.InvariantCulture) + " is empty.", "Give each grid an angle and an offset.");
            string at = "grid " + i.ToString(CultureInfo.InvariantCulture);
            CheckFinite(grid.Angle, at + " angle");
            CheckSpacing(grid.Offset, at + " offset");
            if (grid.Origin is { } origin && (origin.Count != 2 || !IsFinite(origin[0]) || !IsFinite(origin[1])))
            {
                throw Invalid(at + " origin must be [u, v] in metres.", "For example [0, 0].");
            }

            if (grid.Shift is { } shift)
            {
                CheckFinite(shift, at + " shift");
            }

            if (grid.Segments is { } segments)
            {
                CheckSegments(segments, at);
            }
        }

        return grids;
    }

    /// <summary>Names the shape of a pattern: parallel, crosshatch or custom.</summary>
    public static string Kind(IReadOnlyList<FillGridSpec> grids)
    {
        bool continuous = true;
        foreach (FillGridSpec grid in grids)
        {
            continuous &= grid.Segments is not { Count: > 0 };
        }

        if (continuous && grids.Count == 1)
        {
            return "parallel";
        }

        if (continuous && grids.Count == 2)
        {
            double difference = Math.Abs(grids[1].Angle - grids[0].Angle) % 180;
            if (Math.Abs(difference - 90) < 1e-6)
            {
                return "crosshatch";
            }
        }

        return "custom";
    }

    private static void CheckSegments(IReadOnlyList<double> segments, string at)
    {
        if (segments.Count == 0 || segments.Count % 2 != 0 || segments.Count > MaxSegments)
        {
            throw Invalid(at + " segments must hold an even number of lengths, 2 to 64: dash, space, dash, space...", "A dot is a dash of length 0.");
        }

        bool anyPositive = false;
        foreach (double length in segments)
        {
            if (!IsFinite(length) || length < 0)
            {
                throw Invalid(at + " segments must be lengths in metres, zero or more.", "For example [0.006, 0.002].");
            }

            anyPositive |= length > 0;
        }

        if (!anyPositive)
        {
            throw Invalid(at + " segments are all zero.", "Give at least one dash or space a length.");
        }
    }

    private static void CheckSpacing(double value, string argument)
    {
        if (!IsFinite(value) || value <= 0)
        {
            throw Invalid("'" + argument + "' must be above 0 (metres).", "For example 0.003 for lines 3 mm apart.");
        }
    }

    private static void CheckFinite(double value, string argument)
    {
        if (!IsFinite(value))
        {
            throw Invalid("'" + argument + "' must be a finite number.", "For example 45.");
        }
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
