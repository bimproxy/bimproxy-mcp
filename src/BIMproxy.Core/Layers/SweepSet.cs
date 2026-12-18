// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Layers;

/// <summary>
/// One wall sweep or reveal of a wall type, with lengths in internal feet and ids -1 for none.
/// </summary>
public sealed record AssemblySweep(
    bool Reveal,
    bool Exterior,
    long ProfileId,
    long MaterialId,
    double Distance,
    bool FromTop,
    double Offset,
    bool Flipped,
    bool CutsWall,
    bool CutByInserts,
    double Setback,
    bool Horizontal);

/// <summary>The sweeps and reveals of a wall type: validated from the edits, and written for the undo record.</summary>
public static class SweepSet
{
    /// <summary>Most sweeps and reveals per type.</summary>
    public const int MaxSweeps = 20;

    private const string Header = "sweeps";
    private const double MaxLength = 100;

    /// <summary>Gets a value indicating whether <paramref name="text"/> is a record written by <see cref="Encode"/>.</summary>
    public static bool IsEncoded(string? text) =>
        text is not null && text.StartsWith(Header + "\n", StringComparison.Ordinal);

    /// <summary>Validates the edits and converts them to sweeps.</summary>
    /// <param name="edits">The sweeps and reveals the type must have</param>
    /// <param name="toFeet">Converts metres to internal feet</param>
    /// <returns>The sweeps, in order</returns>
    public static IReadOnlyList<AssemblySweep> From(IReadOnlyList<SweepEdit>? edits, Func<double, double> toFeet)
    {
        if (toFeet is null)
        {
            throw new ArgumentNullException(nameof(toFeet));
        }

        if (edits is null)
        {
            throw Invalid("set_sweeps needs 'sweeps'.", "Pass the sweeps and reveals of the type; an empty list removes them all.");
        }

        if (edits.Count > MaxSweeps)
        {
            throw Invalid("At most 20 sweeps and reveals per type.", "Remove some of them.");
        }

        var sweeps = new List<AssemblySweep>(edits.Count);
        foreach (SweepEdit edit in edits)
        {
            bool reveal = edit.Kind switch
            {
                "sweep" => false,
                "reveal" => true,
                _ => throw Invalid("Unknown sweep kind.", "Use 'sweep' or 'reveal'."),
            };
            bool exterior = edit.Side switch
            {
                "exterior" => true,
                "interior" => false,
                _ => throw Invalid("Unknown wall side.", "Use 'exterior' or 'interior'."),
            };
            long profile = edit.ProfileId ?? -1;
            long material = edit.MaterialId ?? -1;
            if (profile == 0 || profile < -1 || material == 0 || material < -1)
            {
                throw Invalid("'profileId' and 'materialId' must be ids or -1 for none.", "Use ids from list_types, list_materials, or omit them.");
            }

            sweeps.Add(new AssemblySweep(
                reveal,
                exterior,
                profile,
                reveal ? -1 : material,
                toFeet(Length(edit.Distance, "distance", allowNegative: false)),
                edit.FromTop == true,
                toFeet(Length(edit.Offset ?? 0, "offset", allowNegative: true)),
                edit.Flipped == true,
                edit.CutsWall == true,
                edit.CutByInserts != false,
                toFeet(Length(edit.Setback ?? 0, "setback", allowNegative: false)),
                edit.Horizontal == true));
        }

        return sweeps;
    }

    /// <summary>Describes the sweeps in one short line.</summary>
    /// <param name="sweeps">The sweeps</param>
    /// <param name="toMetres">Converts internal feet to rounded metres</param>
    /// <returns>The description, <c>none</c> when empty</returns>
    public static string Describe(IReadOnlyList<AssemblySweep> sweeps, Func<double, double> toMetres)
    {
        if (sweeps is null)
        {
            throw new ArgumentNullException(nameof(sweeps));
        }

        if (toMetres is null)
        {
            throw new ArgumentNullException(nameof(toMetres));
        }

        return sweeps.Count == 0
            ? "none"
            : string.Join(
                " | ",
                sweeps.Select(s =>
                    (s.Reveal ? "reveal " : "sweep ") + (s.Exterior ? "exterior " : "interior ") + toMetres(s.Distance).ToString("0.####", CultureInfo.InvariantCulture) + (s.FromTop ? " from top" : " from base")));
    }

    /// <summary>Writes the sweeps, the header first and one sweep per line.</summary>
    /// <param name="sweeps">The sweeps</param>
    /// <returns>The record</returns>
    public static string Encode(IReadOnlyList<AssemblySweep> sweeps)
    {
        if (sweeps is null)
        {
            throw new ArgumentNullException(nameof(sweeps));
        }

        var text = new StringBuilder(Header).Append('\n');
        foreach (AssemblySweep s in sweeps)
        {
            _ = text.Append(string.Join(
                "|",
                Flag(s.Reveal),
                Flag(s.Exterior),
                s.ProfileId.ToString(CultureInfo.InvariantCulture),
                s.MaterialId.ToString(CultureInfo.InvariantCulture),
                Real(s.Distance),
                Flag(s.FromTop),
                Real(s.Offset),
                Flag(s.Flipped),
                Flag(s.CutsWall),
                Flag(s.CutByInserts),
                Real(s.Setback),
                Flag(s.Horizontal))).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Reads sweeps written by <see cref="Encode"/>.</summary>
    /// <param name="text">The record</param>
    /// <returns>The sweeps</returns>
    public static IReadOnlyList<AssemblySweep> Decode(string text)
    {
        if (!IsEncoded(text))
        {
            throw new FormatException("Invalid sweep record header.");
        }

        var sweeps = new List<AssemblySweep>();
        foreach (string line in text.Split(['\n'], StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            string[] f = line.Split('|');
            if (f.Length != 12)
            {
                throw new FormatException("Invalid sweep record: " + line);
            }

            sweeps.Add(new AssemblySweep(
                f[0] == "1",
                f[1] == "1",
                long.Parse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture),
                long.Parse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture),
                double.Parse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture),
                f[5] == "1",
                double.Parse(f[6], NumberStyles.Float, CultureInfo.InvariantCulture),
                f[7] == "1",
                f[8] == "1",
                f[9] == "1",
                double.Parse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture),
                f[11] == "1"));
        }

        return sweeps;
    }

    private static string Flag(bool value) => value ? "1" : "0";

    private static string Real(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static double Length(double value, string name, bool allowNegative)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || Math.Abs(value) > MaxLength || (!allowNegative && value < 0))
        {
            throw Invalid("'" + name + "' of a sweep is out of range.", "Give a length in metres, " + (allowNegative ? "between -100 and 100." : "between 0 and 100."));
        }

        return value;
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
