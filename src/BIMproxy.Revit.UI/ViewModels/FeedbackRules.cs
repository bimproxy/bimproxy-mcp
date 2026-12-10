// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>What the single link of a pill does.</summary>
public enum PillAction
{
    /// <summary>No link: the pill has no button, or its own buttons (Keep, Undo all).</summary>
    None,

    /// <summary>Open the details of the call.</summary>
    CallDetails,

    /// <summary>Open the window on the Activity page.</summary>
    Activity,
}

/// <summary>Plain description of a pill: resource keys and tone, no WPF type.</summary>
/// <param name="LabelKey">Resource key of the generic label (working, count, failed, blocked or refused).</param>
/// <param name="IconKey">Icon resource key, or null while working (a progress line replaces the icon).</param>
/// <param name="Tone">Tone of the icon.</param>
/// <param name="Action">What the single button does.</param>
public sealed record PillPlan(string LabelKey, string? IconKey, UiTone Tone, PillAction Action);

/// <summary>
/// Pure presentation rules of the feedback: plain reasons in History, one calm pill, neutral undo messages and
/// the connection caption of the window rail. No WPF and no resource lookup, so it is unit tested.
/// </summary>
public static class FeedbackRules
{
    /// <summary>Icon of an informational message (neutral, not a warning).</summary>
    public const string InfoIconKey = "Icon.Status";

    /// <summary>Tone of an informational message: the calm accent, never the warning or error colours.</summary>
    public const UiTone InfoTone = UiTone.Accent;

    /// <summary>Resource key of the label of the working pill.</summary>
    public const string WorkingLabelKey = "Overlay_Working";

    /// <summary>Resource key of the label of the failed pill.</summary>
    public const string FailedLabelKey = "Overlay_Failed";

    /// <summary>Resource key of the single link button of every pill.</summary>
    public const string SeeDetailsKey = "Overlay_SeeDetails";

    /// <summary>Resource key of the secondary line of the details of an undo conflict.</summary>
    public const string UndoNoteKey = "History_UndoNote";

    /// <summary>Gets the resource key of the plain reason shown under a History row, or null when the error code has its own friendly label.</summary>
    /// <param name="errorCode">The error code of the call, null for a success.</param>
    /// <returns><c>Reason_Cancelled</c>, <c>Reason_Refused</c>, <c>Reason_RetriedByAi</c> or null.</returns>
    public static string? ReasonKey(string? errorCode)
    {
        if (string.IsNullOrEmpty(errorCode))
        {
            return null;
        }

        return ErrorPresentation.Classify(errorCode) switch
        {
            ErrorKind.Refused => string.Equals(errorCode, ErrorCodes.Cancelled, StringComparison.Ordinal) ? "Reason_Cancelled" : "Reason_Refused",
            ErrorKind.AiAdjusted => "Reason_RetriedByAi",
            _ => null,
        };
    }

    /// <summary>Gets a value indicating whether an error code is the neutral "can no longer be undone" message.</summary>
    /// <param name="errorCode">The error code.</param>
    /// <returns>True for <c>undo_conflict</c>.</returns>
    public static bool IsUndoConflict(string? errorCode) =>
        string.Equals(errorCode, ErrorCodes.UndoConflict, StringComparison.Ordinal);

    /// <summary>Describes the pill to show.</summary>
    /// <param name="kind">Pill kind.</param>
    /// <param name="errorCode">Error code of a failure.</param>
    /// <param name="reason">Why an attention pill needs the user.</param>
    /// <returns>The plan: label key, icon, tone and the single link action.</returns>
    public static PillPlan PlanPill(OverlayPillKind kind, string? errorCode, OverlayAttentionReason reason = OverlayAttentionReason.Failed) => kind switch
    {
        OverlayPillKind.Working => new PillPlan(WorkingLabelKey, null, UiTone.Accent, PillAction.None),
        OverlayPillKind.Pending => new PillPlan(PendingPillText.PendingManyKey, "Icon.Check", UiTone.Accent, PillAction.None),
        _ => reason switch
        {
            OverlayAttentionReason.Blocked => new PillPlan(PendingPillText.BlockedKey, "Icon.WarningTriangle", UiTone.Warn, PillAction.None),
            OverlayAttentionReason.UndoRefused => new PillPlan(PendingPillText.UndoRefusedKey, "Icon.WarningTriangle", UiTone.Warn, PillAction.None),
            _ => IsUndoConflict(errorCode)
                ? new PillPlan(FailedLabelKey, InfoIconKey, InfoTone, PillAction.CallDetails)
                : new PillPlan(FailedLabelKey, "Icon.WarningTriangle", UiTone.Err, PillAction.CallDetails),
        },
    };

    /// <summary>Gets the progress of a working pill for the thin line.</summary>
    /// <param name="current">Completed steps, when known.</param>
    /// <param name="total">Total steps, when known.</param>
    /// <returns>0..1 when measurable, otherwise -1 (indeterminate).</returns>
    public static double ProgressFraction(int? current, int? total) =>
        total is > 0 && current is { } done ? Math.Max(0.0, Math.Min(1.0, (double)done / total.Value)) : -1.0;

    /// <summary>Gets the resource key of the caption under the connection switch of the window rail.</summary>
    /// <param name="accessEnabled">True when AI access is on.</param>
    /// <param name="clientConnected">True when an AI client is connected.</param>
    /// <returns>The key; never an error wording.</returns>
    public static string ConnectionCaptionKey(bool accessEnabled, bool clientConnected) =>
        !accessEnabled ? "Rail_Off" : clientConnected ? "Rail_Connected" : "Rail_Waiting";
}
