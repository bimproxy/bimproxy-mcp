// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BIMproxy.Core.Writes;

/// <summary>A grid line that was removed: its direction and position in metres.</summary>
public sealed record CurtainSnapshotLine(bool Vertical, double Position);

/// <summary>A mullion that was removed: its grid line, the middle of the mullion (internal feet) and its type.</summary>
public sealed record CurtainSnapshotMullion(bool Vertical, double LinePosition, double X, double Y, double Z, long TypeId, bool Pinned);

/// <summary>The type of a panel before a removal: the centre of its cell (internal feet).</summary>
public sealed record CurtainSnapshotPanel(double X, double Y, double Z, long TypeId);

/// <summary>What a removal of grid lines or mullions took out of a curtain wall, in a text the undo record can hold.</summary>
public sealed record CurtainRemovalSnapshot(
    IReadOnlyList<CurtainSnapshotLine> Lines,
    IReadOnlyList<CurtainSnapshotMullion> Mullions,
    IReadOnlyList<CurtainSnapshotPanel> Panels)
{
    /// <summary>Writes the snapshot, one record per line.</summary>
    public string Encode()
    {
        var text = new StringBuilder();
        foreach (CurtainSnapshotLine line in Lines)
        {
            _ = text.Append("L|").Append(Flag(line.Vertical)).Append('|').Append(Number(line.Position)).Append('\n');
        }

        foreach (CurtainSnapshotMullion m in Mullions)
        {
            _ = text.Append("M|").Append(Flag(m.Vertical)).Append('|').Append(Number(m.LinePosition)).Append('|')
                .Append(Number(m.X)).Append('|').Append(Number(m.Y)).Append('|').Append(Number(m.Z)).Append('|')
                .Append(m.TypeId.ToString(CultureInfo.InvariantCulture)).Append('|').Append(Flag(m.Pinned)).Append('\n');
        }

        foreach (CurtainSnapshotPanel p in Panels)
        {
            _ = text.Append("P|").Append(Number(p.X)).Append('|').Append(Number(p.Y)).Append('|').Append(Number(p.Z)).Append('|')
                .Append(p.TypeId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Reads a snapshot written by <see cref="Encode"/>.</summary>
    public static CurtainRemovalSnapshot Decode(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        var lines = new List<CurtainSnapshotLine>();
        var mullions = new List<CurtainSnapshotMullion>();
        var panels = new List<CurtainSnapshotPanel>();
        foreach (string record in text.Split(['\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = record.Split('|');
            switch (f[0])
            {
                case "L" when f.Length == 3:
                    lines.Add(new CurtainSnapshotLine(f[1] == "1", Read(f[2])));
                    break;
                case "M" when f.Length == 8:
                    mullions.Add(new CurtainSnapshotMullion(f[1] == "1", Read(f[2]), Read(f[3]), Read(f[4]), Read(f[5]), long.Parse(f[6], CultureInfo.InvariantCulture), f[7] == "1"));
                    break;
                case "P" when f.Length == 5:
                    panels.Add(new CurtainSnapshotPanel(Read(f[1]), Read(f[2]), Read(f[3]), long.Parse(f[4], CultureInfo.InvariantCulture)));
                    break;
                default:
                    throw new FormatException("Unknown curtain snapshot record: " + record);
            }
        }

        return new CurtainRemovalSnapshot(lines, mullions, panels);
    }

    private static string Flag(bool value) => value ? "1" : "0";

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static double Read(string value) => double.Parse(value, CultureInfo.InvariantCulture);
}
