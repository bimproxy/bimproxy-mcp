// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Presentation;

/// <summary>What a pill says and which buttons it has: resource keys only, no resource lookup and no WPF.</summary>
/// <param name="LabelKey">Resource key of the sentence.</param>
/// <param name="LabelCount">The number for <c>{0}</c> of the sentence, or null when it has none.</param>
/// <param name="ShowUndoAll">True for the Undo all button.</param>
/// <param name="ShowKeep">True for the Keep button.</param>
/// <param name="ShowDetails">True for the "See details" link of a failure.</param>
/// <param name="CountTipKey">Resource key of the tooltip of the count, or null.</param>
public sealed record PillText(
    string LabelKey,
    int? LabelCount,
    bool ShowUndoAll,
    bool ShowKeep,
    bool ShowDetails,
    string? CountTipKey);

/// <summary>The text rules of the pill (ADR 0032): the only strings the pill uses.</summary>
public static class PendingPillText
{
    /// <summary>Key of "1 element changed by AI".</summary>
    public const string PendingOneKey = "Overlay_Pending_One";

    /// <summary>Key of "{0} elements changed by AI".</summary>
    public const string PendingManyKey = "Overlay_Pending_Many";

    /// <summary>Key of the Keep button.</summary>
    public const string KeepKey = "Overlay_Keep";

    /// <summary>Key of the Undo all button.</summary>
    public const string UndoAllKey = "Overlay_UndoAll";

    /// <summary>Key of the label while Undo all runs.</summary>
    public const string UndoingAllKey = "Overlay_UndoingAll";

    /// <summary>Key of the tooltip of Keep.</summary>
    public const string KeepTipKey = "Overlay_Keep_Tip";

    /// <summary>Key of the tooltip of Undo all.</summary>
    public const string UndoAllTipKey = "Overlay_UndoAll_Tip";

    /// <summary>Key of the tooltip of the count when it is a link.</summary>
    public const string ShowTipKey = "Overlay_Pending_Show_Tip";

    /// <summary>Key of the tooltip of the count in a workshared document.</summary>
    public const string SharedTipKey = "Overlay_Pending_Shared_Tip";

    /// <summary>Key of the sentence of a set that cannot be undone together.</summary>
    public const string BlockedKey = "Overlay_Blocked";

    /// <summary>Key of the tooltip that explains a blocked set.</summary>
    public const string BlockedTipKey = "Overlay_Blocked_Tip";

    /// <summary>Key of the tooltip that explains a refused Undo all.</summary>
    public const string UndoRefusedTipKey = "Overlay_UndoRefused_Tip";

    /// <summary>Key of the sentence of a refused Undo all.</summary>
    public const string UndoRefusedKey = "Overlay_UndoRefused";

    /// <summary>Key of the label of the working pill.</summary>
    public const string WorkingKey = "Overlay_Working";

    /// <summary>Key of the sentence of a failure.</summary>
    public const string FailedKey = "Overlay_Failed";

    /// <summary>Key of the "See details" link of a failure.</summary>
    public const string SeeDetailsKey = "Overlay_SeeDetails";

    /// <summary>Gets the keys of the pending pill: each must exist in both resource files.</summary>
    public static IReadOnlyList<string> NewKeys { get; } =
    [
        PendingOneKey,
        PendingManyKey,
        KeepKey,
        UndoAllKey,
        UndoingAllKey,
        KeepTipKey,
        UndoAllTipKey,
        ShowTipKey,
        BlockedKey,
        UndoRefusedKey,
        SharedTipKey,
        BlockedTipKey,
        UndoRefusedTipKey,
    ];

    /// <summary>Gets the key of the count sentence: singular for one element, plural otherwise.</summary>
    /// <param name="elementCount">Number of elements.</param>
    /// <returns>The resource key.</returns>
    public static string CountKey(int elementCount) => elementCount == 1 ? PendingOneKey : PendingManyKey;

    /// <summary>Describes a pill: its sentence and its buttons.</summary>
    /// <param name="pill">The pill.</param>
    /// <param name="liveViewEnabled">True when the live view is on (the count is then a link).</param>
    /// <param name="workshared">True in a workshared document (the count says that synchronizing publishes).</param>
    /// <returns>The texts.</returns>
    public static PillText Describe(OverlayPill pill, bool liveViewEnabled, bool workshared)
    {
        if (pill is null)
        {
            throw new ArgumentNullException(nameof(pill));
        }

        switch (pill.Kind)
        {
            case OverlayPillKind.Working:
                return new PillText(pill.IsUndoingAll ? UndoingAllKey : WorkingKey, null, false, false, false, null);

            case OverlayPillKind.Pending:
                return new PillText(
                    CountKey(pill.ElementCount),
                    pill.ElementCount,
                    ShowUndoAll: true,
                    ShowKeep: true,
                    ShowDetails: false,
                    CountTipKey: liveViewEnabled ? ShowTipKey : workshared ? SharedTipKey : null);

            default:
                return pill.Reason switch
                {
                    OverlayAttentionReason.Blocked => new PillText(BlockedKey, null, false, true, false, BlockedTipKey),
                    OverlayAttentionReason.UndoRefused => new PillText(UndoRefusedKey, null, false, true, false, UndoRefusedTipKey),
                    _ => new PillText(FailedKey, null, false, false, true, null),
                };
        }
    }
}
