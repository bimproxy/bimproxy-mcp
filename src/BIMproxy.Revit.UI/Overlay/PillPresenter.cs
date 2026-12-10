// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows.Input;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI.Overlay;

/// <summary>What the buttons of the pill do. A null command hides the matching button or link.</summary>
/// <param name="Keep">Keep.</param>
/// <param name="UndoAll">Undo all.</param>
/// <param name="Details">The "See details" link of a failure.</param>
/// <param name="ShowElements">Shows the changed elements in the view; null when the live view is off (the count is plain text).</param>
/// <param name="Workshared">True in a workshared document.</param>
public sealed record PillActions(
    ICommand? Keep,
    ICommand? UndoAll,
    ICommand? Details,
    ICommand? ShowElements,
    bool Workshared);

/// <summary>Fills the view model of the pill from a scheduled pill: texts from the resources, buttons from the actions.</summary>
public static class PillPresenter
{
    /// <summary>Applies a pill (or none) to the view model.</summary>
    /// <param name="model">The view model of the stack.</param>
    /// <param name="pill">The pill, or null for nothing.</param>
    /// <param name="actions">What the buttons do.</param>
    public static void Apply(OverlayViewModel model, OverlayPill? pill, PillActions actions)
    {
        if (model is null)
        {
            throw new ArgumentNullException(nameof(model));
        }

        if (actions is null)
        {
            throw new ArgumentNullException(nameof(actions));
        }

        if (pill is null)
        {
            model.HasPill = false;
            model.PillActionLabel = string.Empty;
            model.PillActionCommand = null;
            model.KeepLabel = string.Empty;
            model.UndoAllLabel = string.Empty;
            model.CountCommand = null;
            model.CountTip = string.Empty;
            model.NotifyContentChanged();
            return;
        }

        PillPlan plan = FeedbackRules.PlanPill(pill.Kind, pill.ErrorCode, pill.Reason);
        PillText text = PendingPillText.Describe(pill, liveViewEnabled: actions.ShowElements is not null, actions.Workshared);

        model.PillKind = pill.Kind;
        if (plan.IconKey is not null)
        {
            model.PillIconKey = plan.IconKey;
        }

        model.PillTone = plan.Tone;
        model.PillProgress = pill.Kind == OverlayPillKind.Working
            ? FeedbackRules.ProgressFraction(pill.ProgressCurrent, pill.ProgressTotal)
            : -1.0;
        model.PillLabel = text.LabelCount is { } count ? UiStrings.Format(text.LabelKey, count) : UiStrings.Get(text.LabelKey);

        model.PillActionLabel = text.ShowDetails ? UiStrings.Get(PendingPillText.SeeDetailsKey) : string.Empty;
        model.PillActionCommand = text.ShowDetails ? actions.Details : null;
        model.UndoAllLabel = text.ShowUndoAll ? UiStrings.Get(PendingPillText.UndoAllKey) : string.Empty;
        model.UndoAllCommand = actions.UndoAll;
        model.UndoAllTip = text.ShowUndoAll ? UiStrings.Get(PendingPillText.UndoAllTipKey) : string.Empty;
        model.KeepLabel = text.ShowKeep ? UiStrings.Get(PendingPillText.KeepKey) : string.Empty;
        model.KeepCommand = actions.Keep;
        model.KeepTip = text.ShowKeep ? UiStrings.Get(PendingPillText.KeepTipKey) : string.Empty;
        model.CountCommand = pill.Kind == OverlayPillKind.Pending ? actions.ShowElements : null;
        model.CountTip = text.CountTipKey is { } tip ? UiStrings.Get(tip) : string.Empty;

        model.HasPill = true;
        model.NotifyContentChanged();
    }
}
