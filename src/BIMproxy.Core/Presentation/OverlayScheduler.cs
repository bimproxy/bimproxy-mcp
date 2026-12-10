// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Core.Activity;

namespace BIMproxy.Core.Presentation;

/// <summary>What the floating pill shows: one pill, three states.</summary>
public enum OverlayPillKind
{
    /// <summary>The AI is acting: the label of the current action, no button.</summary>
    Working,

    /// <summary>The AI changed the model and the user has not chosen yet: the count, Undo all and Keep.</summary>
    Pending,

    /// <summary>Something needs the user: one sentence and at most one button.</summary>
    Attention,
}

/// <summary>Why the pill is in the <see cref="OverlayPillKind.Attention"/> state.</summary>
public enum OverlayAttentionReason
{
    /// <summary>Not an attention pill.</summary>
    None,

    /// <summary>A real failure of an action (link to its details).</summary>
    Failed,

    /// <summary>The pending changes cannot be undone together (Keep only).</summary>
    Blocked,

    /// <summary>Undo all was refused and nothing was undone (Keep only).</summary>
    UndoRefused,
}

/// <summary>What has the highest priority at the top-right anchor.</summary>
public enum OverlayTop
{
    /// <summary>Nothing to show.</summary>
    None,

    /// <summary>A pending-changes pill.</summary>
    Pending,

    /// <summary>A working pill.</summary>
    Working,

    /// <summary>An attention pill (failure, blocked set, refused undo).</summary>
    Attention,

    /// <summary>At least one approval card (always above everything else).</summary>
    Approval,
}

/// <summary>The single pill to display.</summary>
/// <param name="Kind">Pill kind.</param>
/// <param name="CallId">Call the pill is about.</param>
/// <param name="Tool">Tool name (label source).</param>
/// <param name="ErrorCode">Error code of a failure (<see cref="OverlayAttentionReason.Failed"/>).</param>
/// <param name="ProgressCurrent">Completed steps while working, when measurable.</param>
/// <param name="ProgressTotal">Total steps while working, when measurable.</param>
/// <param name="IsBatch">True when the call is a whole batch: one pill for all its steps.</param>
public sealed record OverlayPill(
    OverlayPillKind Kind,
    string CallId,
    string Tool,
    string? ErrorCode,
    int? ProgressCurrent,
    int? ProgressTotal,
    bool IsBatch)
{
    /// <summary>Gets the number of elements changed by the AI (pending pill, and the blocked or refused attention pills).</summary>
    public int ElementCount { get; init; }

    /// <summary>Gets why the pill needs attention (<see cref="OverlayAttentionReason.None"/> for the other kinds).</summary>
    public OverlayAttentionReason Reason { get; init; }

    /// <summary>Gets a value indicating whether the working pill is the user's Undo all (label "Undoing...", no button).</summary>
    public bool IsUndoingAll { get; init; }
}

/// <summary>
/// Decides which pill the user sees from the activity feed and the pending set. Pure and clock-driven so it is tested
/// without UI: priority approval, failure, working, then the pending set (pending, or attention when it cannot be undone
/// together); a working pill only after 400 ms; a write that succeeds shows nothing by itself (the pending set does); a
/// failure pill (6 s) only for real failures; hovering pauses the timer of the failure.
/// </summary>
public sealed class OverlayScheduler
{
    /// <summary>An action must last this long before the working pill appears (no flicker for fast reads).</summary>
    public static readonly TimeSpan WorkingDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>How long the failure pill stays.</summary>
    public static readonly TimeSpan FailedDuration = TimeSpan.FromSeconds(6);

    /// <summary>Maximum number of approval cards shown at once; the others are counted ("+N").</summary>
    public const int MaxVisibleApprovals = 3;

    /// <summary>Name of the tool that undoes an action, or the whole pending set.</summary>
    public const string UndoActionTool = "undo_action";

    /// <summary>Name of the tool that runs a whole batch of writes.</summary>
    public const string BatchTool = "execute_batch";

    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, ActiveCall> _active = new(StringComparer.Ordinal);
    private long _order;
    private OverlayPill? _failed;
    private DateTimeOffset _failedUntil;
    private DateTimeOffset? _pausedAt;
    private PendingSnapshot? _pending;
    private bool _undoingAll;
    private bool _undoRefused;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="clock">Time source; tests pass a fake clock.</param>
    public OverlayScheduler(Func<DateTimeOffset> clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Gets or sets the number of approvals waiting for the user.</summary>
    public int PendingApprovals { get; set; }

    /// <summary>Gets a value indicating whether the pointer is over the pill (timers paused).</summary>
    public bool IsHovered => _pausedAt is not null;

    /// <summary>Gets the highest priority content at the anchor.</summary>
    public OverlayTop Top
    {
        get
        {
            if (PendingApprovals > 0)
            {
                return OverlayTop.Approval;
            }

            return Current?.Kind switch
            {
                OverlayPillKind.Attention => OverlayTop.Attention,
                OverlayPillKind.Working => OverlayTop.Working,
                OverlayPillKind.Pending => OverlayTop.Pending,
                _ => OverlayTop.None,
            };
        }
    }

    /// <summary>Gets the pill to show now, or null. Priority: failure, working, then the pending set.</summary>
    public OverlayPill? Current
    {
        get
        {
            DateTimeOffset now = _pausedAt ?? _clock();
            if (_failed is not null && now < _failedUntil)
            {
                return _failed;
            }

            if (_undoingAll)
            {
                return new OverlayPill(OverlayPillKind.Working, string.Empty, UndoActionTool, null, null, null, false) { IsUndoingAll = true };
            }

            if (FindWorking(now) is { } working)
            {
                return working;
            }

            return PendingPill();
        }
    }

    /// <summary>Gets a value indicating whether something is pending that needs the display timer to keep running.</summary>
    public bool IsBusy => _active.Count > 0 || Current is not null || PendingApprovals > 0;

    /// <summary>Splits a number of pending approvals into the visible cards and the "+N" remainder.</summary>
    /// <param name="pending">Number of pending approvals.</param>
    /// <returns>The number of cards to show and the number of hidden ones.</returns>
    public static (int Visible, int More) StackApprovals(int pending)
    {
        if (pending <= 0)
        {
            return (0, 0);
        }

        int visible = Math.Min(pending, MaxVisibleApprovals);
        return (visible, pending - visible);
    }

    /// <summary>Applies an activity event. Events of hidden clients and internal calls must be dropped by the caller or are ignored here.</summary>
    /// <param name="activity">The event.</param>
    /// <returns>True when what is displayed may have changed.</returns>
    public bool OnActivity(ActivityEvent activity)
    {
        if (activity is null)
        {
            throw new ArgumentNullException(nameof(activity));
        }

        if (ClientDisplayName.IsHiddenActivity(activity))
        {
            return false;
        }

        DateTimeOffset now = _clock();
        switch (activity.State)
        {
            case ActivityState.Received:
            case ActivityState.Queued:
            case ActivityState.WaitingForRevit:
            case ActivityState.Reading:
            case ActivityState.Modifying:
                Track(activity, now);
                return true;

            case ActivityState.Completed:
                // A read finishes silently, and so does a write: the pending set speaks for it.
                _ = _active.Remove(activity.CallId);
                return true;

            case ActivityState.Cancelled:
                return _active.Remove(activity.CallId);

            case ActivityState.Failed:
                return Fail(activity, now);

            default:
                return false;
        }
    }

    /// <summary>Pauses (pointer over the pill) or resumes the expiry timer of the failure; the time spent paused is given back.</summary>
    /// <param name="hovered">True while the pointer is over the pill.</param>
    public void SetHovered(bool hovered)
    {
        if (hovered)
        {
            _pausedAt ??= _clock();
            return;
        }

        if (_pausedAt is not { } pausedAt)
        {
            return;
        }

        TimeSpan paused = _clock() - pausedAt;
        _pausedAt = null;
        _failedUntil += paused;
    }

    /// <summary>Drops the failure pill at once (the user used its button).</summary>
    public void Dismiss() => _failed = null;

    /// <summary>
    /// Sets the pending set of the active document (null when there is none). Call it when the set changes and when the
    /// user activates another document, not on a timer: any such call also ends a refused Undo all.
    /// </summary>
    /// <param name="snapshot">The set; null or empty for nothing pending.</param>
    public void SetPending(PendingSnapshot? snapshot)
    {
        _pending = snapshot is { ElementCount: > 0 } ? snapshot : null;
        _undoRefused = false;
    }

    /// <summary>The user asked Undo all: the pill is Working, with no button, until <see cref="EndUndoAll"/>.</summary>
    public void BeginUndoAll()
    {
        _undoingAll = true;
        _undoRefused = false;
    }

    /// <summary>Undo all ended.</summary>
    /// <param name="refused">True when it was refused and nothing was undone: the pill says so and offers Keep.</param>
    public void EndUndoAll(bool refused)
    {
        _undoingAll = false;
        _undoRefused = refused;
    }

    private void Track(ActivityEvent activity, DateTimeOffset now)
    {
        bool modifying = activity.State == ActivityState.Modifying;
        if (_active.TryGetValue(activity.CallId, out ActiveCall? existing))
        {
            existing.SawModify |= modifying;
            if (activity.ProgressTotal is > 0)
            {
                existing.Current = activity.ProgressCurrent;
                existing.Total = activity.ProgressTotal;
            }

            return;
        }

        _active[activity.CallId] = new ActiveCall(activity.Tool, now, ++_order)
        {
            SawModify = modifying,
            Current = activity.ProgressTotal is > 0 ? activity.ProgressCurrent : null,
            Total = activity.ProgressTotal is > 0 ? activity.ProgressTotal : null,
        };
    }

    private bool Fail(ActivityEvent activity, DateTimeOffset now)
    {
        _ = _active.Remove(activity.CallId);
        if (!ErrorPresentation.IsRealFailure(activity.ErrorCode))
        {
            return true;
        }

        _failed = new OverlayPill(OverlayPillKind.Attention, activity.CallId, activity.Tool, activity.ErrorCode, null, null, IsBatchTool(activity.Tool))
        {
            Reason = OverlayAttentionReason.Failed,
        };
        _failedUntil = now + FailedDuration;
        return true;
    }

    private OverlayPill? FindWorking(DateTimeOffset now)
    {
        ActiveCall? best = null;
        string? bestId = null;
        foreach (KeyValuePair<string, ActiveCall> pair in _active)
        {
            ActiveCall call = pair.Value;
            if (now - call.FirstSeen < WorkingDelay)
            {
                continue;
            }

            bool better = best is null
                || (call.SawModify && !best.SawModify)
                || (call.SawModify == best.SawModify && call.Order > best.Order);
            if (better)
            {
                best = call;
                bestId = pair.Key;
            }
        }

        return best is null
            ? null
            : new OverlayPill(OverlayPillKind.Working, bestId!, best.Tool, null, best.Current, best.Total, IsBatchTool(best.Tool));
    }

    private OverlayPill? PendingPill()
    {
        if (_pending is not { } pending)
        {
            return null;
        }

        if (_undoRefused)
        {
            return AttentionPill(pending, OverlayAttentionReason.UndoRefused);
        }

        return pending.CanUndoAll
            ? new OverlayPill(OverlayPillKind.Pending, string.Empty, string.Empty, null, null, null, false) { ElementCount = pending.ElementCount }
            : AttentionPill(pending, OverlayAttentionReason.Blocked);
    }

    private static OverlayPill AttentionPill(PendingSnapshot pending, OverlayAttentionReason reason) =>
        new(OverlayPillKind.Attention, string.Empty, string.Empty, null, null, null, false)
        {
            ElementCount = pending.ElementCount,
            Reason = reason,
        };

    private static bool IsBatchTool(string tool) => string.Equals(tool, BatchTool, StringComparison.Ordinal);

    private sealed class ActiveCall
    {
        public ActiveCall(string tool, DateTimeOffset firstSeen, long order)
        {
            Tool = tool;
            FirstSeen = firstSeen;
            Order = order;
        }

        public string Tool { get; }

        public DateTimeOffset FirstSeen { get; }

        public long Order { get; }

        public bool SawModify { get; set; }

        public int? Current { get; set; }

        public int? Total { get; set; }
    }
}
