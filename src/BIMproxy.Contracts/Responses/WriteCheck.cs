// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Contracts.Responses;

/// <summary>One finding of a write check: the elements concerned and, when known, where and how much.</summary>
/// <param name="Ids">Element ids concerned, the touched element first; at most <see cref="WriteCheck.MaxIdsPerItem"/>.</param>
/// <param name="At">Point <c>[x, y, z]</c> in metres in the project frame; null when there is none.</param>
/// <param name="Measure">One number whose meaning is fixed per code (metres or degrees, see <see cref="WriteCheckCodes"/>); null when none.</param>
/// <param name="Detail">Text of the Revit warning (<c>revit_warning</c> only); null otherwise. The only model text of the check.</param>
[Description("One finding: element ids, optional point [x, y, z] in metres, optional measure, optional Revit warning text.")]
public sealed record WriteCheckItem(
    IReadOnlyList<long> Ids,
    IReadOnlyList<double>? At = null,
    double? Measure = null,
    ModelText? Detail = null);

/// <summary>The findings of one code in a write check.</summary>
/// <param name="Code">Code of the closed list <see cref="WriteCheckCodes"/>.</param>
/// <param name="Count">Number of findings of this code, which may exceed the items listed.</param>
/// <param name="Fix">Constant sentence written by BIMproxy: what to do about it.</param>
/// <param name="Items">The findings listed (the report holds at most <see cref="WriteCheck.MaxItems"/> items in all).</param>
[Description("Findings of one code: how many, what to do, and the first ones.")]
public sealed record WriteCheckIssue(
    string Code,
    int Count,
    string Fix,
    IReadOnlyList<WriteCheckItem> Items);

/// <summary>What the verification did not examine, and why.</summary>
/// <param name="Reason">Reason of the closed list <see cref="WriteCheckSkipReasons"/>.</param>
/// <param name="Code">The rule concerned; null when the whole verification is concerned.</param>
/// <param name="Checked">Elements examined, for a sample; null otherwise.</param>
/// <param name="Of">Elements in all, for a sample; null otherwise.</param>
[Description("Part of the verification that did not run, with its reason.")]
public sealed record WriteCheckSkipped(
    string Reason,
    string? Code = null,
    int? Checked = null,
    int? Of = null);

/// <summary>
/// Short verification report on what a write touched (docs/adr/0031-post-write-verification.md). It informs and never
/// cancels the write. Empty <see cref="Issues"/> and <see cref="Skipped"/> are absent from the JSON, not empty arrays.
/// </summary>
/// <param name="Ok">True when no issue was found among what was examined.</param>
/// <param name="Checked">Touched elements examined.</param>
/// <param name="Issues">One entry per code; null when there is none.</param>
/// <param name="Skipped">What was not examined; null when nothing was skipped.</param>
[Description("Verification of what the write touched: ok, number of elements examined, issues by code, parts skipped. Informs; the write is kept.")]
public sealed record WriteCheck(
    bool Ok,
    int Checked,
    IReadOnlyList<WriteCheckIssue>? Issues = null,
    IReadOnlyList<WriteCheckSkipped>? Skipped = null)
{
    /// <summary>Maximum number of items in a report, all codes together (ADR 0031 section 5).</summary>
    public const int MaxItems = 20;

    /// <summary>Maximum number of element ids in one item (ADR 0031 section 3).</summary>
    public const int MaxIdsPerItem = 5;
}

/// <summary>Closed list of issue codes of a write check (ADR 0031 section 4). Listed in the order issues are served.</summary>
public static class WriteCheckCodes
{
    /// <summary>A warning or failure Revit raised during the write. No measure.</summary>
    public const string RevitWarning = "revit_warning";

    /// <summary>A touched element has the same category, type and position as another. No measure.</summary>
    public const string Duplicate = "duplicate";

    /// <summary>A touched straight wall overlaps a collinear wall. Measure: overlap length in metres.</summary>
    public const string Overlap = "overlap";

    /// <summary>A free wall end would reach another wall if extended along its axis. Measure: gap in metres.</summary>
    public const string WallEndNearMiss = "wall_end_near_miss";

    /// <summary>A touched straight wall is almost parallel to a grid. Measure: angle in degrees.</summary>
    public const string OffAxis = "off_axis";

    /// <summary>A touched room is placed but has no area. No measure.</summary>
    public const string RoomNotEnclosed = "room_not_enclosed";

    /// <summary>A touched room has no location. No measure.</summary>
    public const string RoomNotPlaced = "room_not_placed";

    /// <summary>A touched door or window has no host. No measure.</summary>
    public const string HostMissing = "host_missing";

    /// <summary>A touched level-based element has no level. No measure.</summary>
    public const string NoLevel = "no_level";

    /// <summary>A touched element uses a type the practice charter does not allow for its category (ADR 0034). No measure.</summary>
    public const string OffCharter = "off_charter";

    /// <summary>Every code, in the order issues are served.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        RevitWarning,
        Duplicate,
        Overlap,
        WallEndNearMiss,
        OffAxis,
        RoomNotEnclosed,
        RoomNotPlaced,
        HostMissing,
        NoLevel,
        OffCharter,
    ];
}

/// <summary>Closed list of reasons a part of the verification was skipped (ADR 0031 section 5).</summary>
public static class WriteCheckSkipReasons
{
    /// <summary>Only the first touched elements in id order were examined (<c>checked</c> of <c>of</c>).</summary>
    public const string Sampled = "sampled";

    /// <summary>The time budget was spent; the remaining rules did not run.</summary>
    public const string TimeBudget = "time_budget";

    /// <summary>Reading the facts failed; the write is not affected.</summary>
    public const string ProbeFailed = "probe_failed";

    /// <summary>Every reason.</summary>
    public static IReadOnlyList<string> All { get; } = [Sampled, TimeBudget, ProbeFailed];
}
