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

/// <summary>One validated edit of the vertical regions of a wall type; lengths in internal feet.</summary>
/// <param name="Action">split, merge or assign</param>
/// <param name="RegionId">Region of a split or an assign, or null</param>
/// <param name="Layer">Layer index, or null</param>
/// <param name="Horizontal">Split: true for a horizontal line</param>
/// <param name="At">Split: position of the line</param>
/// <param name="SegmentId">Merge: the shared segment</param>
public sealed record RegionOp(string Action, int? RegionId, int? Layer, bool Horizontal, double At, int? SegmentId);

/// <summary>
/// One inverse step of a region edit, addressed by points inside the regions because ids change: <c>unsplit</c> merges the
/// two regions around a point pair, <c>resplit</c> cuts a region again, <c>reassign</c> gives a region its layer back.
/// </summary>
/// <param name="Kind">unsplit, resplit or reassign</param>
/// <param name="Horizontal">Orientation of the line</param>
/// <param name="LayerA">Layer of the first region (the merged one for unsplit)</param>
/// <param name="LayerB">Layer of the second region</param>
/// <param name="LineU">resplit: point on the line, u</param>
/// <param name="LineV">resplit: point on the line, v</param>
/// <param name="AU">Point inside the first region, u</param>
/// <param name="AV">Point inside the first region, v</param>
/// <param name="BU">Point inside the second region, u</param>
/// <param name="BV">Point inside the second region, v</param>
public sealed record RegionStep(string Kind, bool Horizontal, int LayerA, int LayerB, double LineU, double LineV, double AU, double AV, double BU, double BV);

/// <summary>The edits of the vertical regions of a wall type: validated from the request, and the undo steps written for the record.</summary>
public static class RegionSet
{
    /// <summary>Most region edits per call.</summary>
    public const int MaxEdits = 20;

    /// <summary>Step kind: merge the two regions the points lie in.</summary>
    public const string Unsplit = "unsplit";

    /// <summary>Step kind: split a region again and give both parts their layer.</summary>
    public const string Resplit = "resplit";

    /// <summary>Step kind: give a region its layer back.</summary>
    public const string Reassign = "reassign";

    private const string Header = "regions";
    private const double MaxLength = 100;

    /// <summary>Gets a value indicating whether <paramref name="text"/> is a record written by <see cref="Encode"/>.</summary>
    public static bool IsEncoded(string? text) =>
        text is not null && text.StartsWith(Header + "\n", StringComparison.Ordinal);

    /// <summary>Validates the edits.</summary>
    /// <param name="edits">The edits, in order</param>
    /// <param name="toFeet">Converts metres to internal feet</param>
    /// <returns>The edits with their lengths in feet</returns>
    public static IReadOnlyList<RegionOp> From(IReadOnlyList<RegionEdit>? edits, Func<double, double> toFeet)
    {
        if (toFeet is null)
        {
            throw new ArgumentNullException(nameof(toFeet));
        }

        if (edits is null || edits.Count == 0)
        {
            throw Invalid("set_regions needs 'regions'.", "Pass 1 to 20 edits: split, merge or assign.");
        }

        if (edits.Count > MaxEdits)
        {
            throw Invalid("At most 20 region edits per call.", "Split the edits into several calls.");
        }

        var ops = new List<RegionOp>(edits.Count);
        foreach (RegionEdit edit in edits)
        {
            switch (edit.Action)
            {
                case "split":
                    {
                        if ((edit.RegionId is null) == (edit.Layer is null))
                        {
                            throw Invalid("A 'split' edit needs 'regionId' or 'layer', not both.", "Give the region to split, or the layer whose region holds the line.");
                        }

                        bool horizontal = edit.Direction switch
                        {
                            "horizontal" => true,
                            "vertical" => false,
                            _ => throw Invalid("A 'split' edit needs 'direction'.", "Use 'horizontal' or 'vertical'."),
                        };
                        if (edit.At is not { } at || double.IsNaN(at) || double.IsInfinity(at) || Math.Abs(at) > MaxLength)
                        {
                            throw Invalid("A 'split' edit needs 'at' in metres, between -100 and 100.", "Give the position of the line in the coordinates of list_types 'regions'.");
                        }

                        ops.Add(new RegionOp("split", Index(edit.RegionId, "regionId"), Index(edit.Layer, "layer"), horizontal, toFeet(at), null));
                        break;
                    }

                case "merge":
                    if (edit.SegmentId is null || edit.Layer is null)
                    {
                        throw Invalid("A 'merge' edit needs 'segmentId' and 'layer'.", "Give the segment the two regions share and the layer the merged region takes.");
                    }

                    ops.Add(new RegionOp("merge", null, Index(edit.Layer, "layer"), false, 0, Index(edit.SegmentId, "segmentId")));
                    break;
                case "assign":
                    if (edit.RegionId is null || edit.Layer is null)
                    {
                        throw Invalid("An 'assign' edit needs 'regionId' and 'layer'.", "Give the region and the layer index it takes.");
                    }

                    ops.Add(new RegionOp("assign", Index(edit.RegionId, "regionId"), Index(edit.Layer, "layer"), false, 0, null));
                    break;
                default:
                    throw Invalid("Unknown region action.", "Use 'split', 'merge' or 'assign'.");
            }
        }

        return ops;
    }

    /// <summary>Describes the steps in one short line.</summary>
    /// <param name="steps">The steps</param>
    /// <returns>The description, <c>none</c> when empty</returns>
    public static string Describe(IReadOnlyList<RegionStep> steps)
    {
        if (steps is null)
        {
            throw new ArgumentNullException(nameof(steps));
        }

        return steps.Count == 0 ? "none" : string.Join(" | ", steps.Select(s => s.Kind));
    }

    /// <summary>Writes the steps, the header first and one step per line.</summary>
    /// <param name="steps">The steps, in the order the edits were made</param>
    /// <returns>The record</returns>
    public static string Encode(IReadOnlyList<RegionStep> steps)
    {
        if (steps is null)
        {
            throw new ArgumentNullException(nameof(steps));
        }

        var text = new StringBuilder(Header).Append('\n');
        foreach (RegionStep s in steps)
        {
            _ = text.Append(string.Join(
                "|",
                s.Kind,
                s.Horizontal ? "1" : "0",
                s.LayerA.ToString(CultureInfo.InvariantCulture),
                s.LayerB.ToString(CultureInfo.InvariantCulture),
                Real(s.LineU),
                Real(s.LineV),
                Real(s.AU),
                Real(s.AV),
                Real(s.BU),
                Real(s.BV))).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Reads steps written by <see cref="Encode"/>.</summary>
    /// <param name="text">The record</param>
    /// <returns>The steps, in the order the edits were made</returns>
    public static IReadOnlyList<RegionStep> Decode(string text)
    {
        if (!IsEncoded(text))
        {
            throw new FormatException("Invalid region record header.");
        }

        var steps = new List<RegionStep>();
        foreach (string line in text.Split(['\n'], StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            string[] f = line.Split('|');
            if (f.Length != 10 || f[0] is not (Unsplit or Resplit or Reassign))
            {
                throw new FormatException("Invalid region step: " + line);
            }

            steps.Add(new RegionStep(
                f[0],
                f[1] == "1",
                int.Parse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture),
                int.Parse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture),
                Parse(f[4]),
                Parse(f[5]),
                Parse(f[6]),
                Parse(f[7]),
                Parse(f[8]),
                Parse(f[9])));
        }

        return steps;
    }

    private static double Parse(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string Real(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static int? Index(int? value, string name)
    {
        if (value is < 0)
        {
            throw Invalid("'" + name + "' cannot be negative.", "Use an id or index from list_types.");
        }

        return value;
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
