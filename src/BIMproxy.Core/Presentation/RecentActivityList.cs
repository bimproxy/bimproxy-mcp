// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Core.Activity;

namespace BIMproxy.Core.Presentation;

/// <summary>One tracked call in the live activity feed.</summary>
/// <param name="CallId">Call identifier.</param>
/// <param name="Tool">Tool name.</param>
/// <param name="State">Latest activity state.</param>
/// <param name="UiState">Mapped UI state.</param>
/// <param name="StartedAt">When the call started.</param>
/// <param name="UpdatedAt">When the latest state change happened.</param>
/// <param name="Duration">Total duration for completed/failed/cancelled calls.</param>
/// <param name="ErrorCode">Error code for failed calls.</param>
/// <param name="Cause">Technical waiting cause when <paramref name="State"/> is <see cref="ActivityState.WaitingForRevit"/>.</param>
/// <param name="ProgressCurrent">Completed step count when measurable.</param>
/// <param name="ProgressTotal">Total step count when measurable.</param>
public sealed record ActivityItem(
    string CallId,
    string Tool,
    ActivityState State,
    UiState UiState,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    TimeSpan? Duration,
    string? ErrorCode,
    string? Cause,
    int? ProgressCurrent = null,
    int? ProgressTotal = null)
{
    /// <summary>Gets a value indicating whether the call is still running.</summary>
    public bool IsActive => StatePresentationMapper.IsInProgress(State);

    /// <summary>Gets how the failure is presented, or null when the call did not fail.</summary>
    public ErrorKind? ErrorKind => ErrorCode is null ? null : ErrorPresentation.Classify(ErrorCode);

    /// <summary>Gets a value indicating whether this call requires user intervention in Revit.</summary>
    public bool NeedsUser => State == ActivityState.WaitingForRevit && StatePresentationMapper.IsUserActionableCause(Cause);
}

/// <summary>
/// Pure, deterministic state container for live activity events: tracks the active call,
/// any user-blocking waiting state, the recent list (last 5 for compact, up to 100 for Activity page),
/// and the unread error indicator for the ribbon badge.
/// </summary>
public sealed class RecentActivityList
{
    /// <summary>Maximum number of recent items shown in the compact panel.</summary>
    public const int DefaultCompactLimit = 5;

    /// <summary>Maximum number of items kept in the full live activity feed.</summary>
    public const int DefaultMaxItems = 100;

    private readonly int _maxItems;
    private readonly List<ActivityItem> _items = [];

    /// <summary>Initializes a new instance.</summary>
    /// <param name="maxItems">Maximum number of items retained; defaults to <see cref="DefaultMaxItems"/>.</param>
    public RecentActivityList(int maxItems = DefaultMaxItems)
    {
        if (maxItems <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems), "Maximum items must be positive.");
        }

        _maxItems = maxItems;
    }

    /// <summary>Gets all tracked items, newest first.</summary>
    public IReadOnlyList<ActivityItem> Items => _items;

    /// <summary>Gets the most recent active (in-progress) call, or null when idle.</summary>
    public ActivityItem? CurrentAction
    {
        get
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].IsActive)
                {
                    return _items[i];
                }
            }

            return null;
        }
    }

    /// <summary>Gets the most recent active call that requires user action (e.g. an open Revit dialog), or null.</summary>
    public ActivityItem? NeedsUserItem
    {
        get
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].NeedsUser)
                {
                    return _items[i];
                }
            }

            return null;
        }
    }

    /// <summary>Gets a value indicating whether an error has occurred since <see cref="AcknowledgeErrors"/> was last called.</summary>
    public bool HasUnreadError { get; private set; }

    /// <summary>Applies an incoming <see cref="ActivityEvent"/> to the list.</summary>
    /// <param name="activity">The event.</param>
    /// <returns>True when the list changed; false when a stale out-of-order waiting event was ignored.</returns>
    public bool Apply(ActivityEvent activity)
    {
        if (activity is null)
        {
            throw new ArgumentNullException(nameof(activity));
        }

        if (ClientDisplayName.IsHiddenActivity(activity))
        {
            // Test clients and internal calls stay in the journal but never reach a list the user sees.
            return false;
        }

        int existingIndex = FindIndex(activity.CallId);
        if (activity.State == ActivityState.Failed && ErrorPresentation.Classify(activity.ErrorCode) == ErrorKind.Handshake)
        {
            // Not an error and not a failure: the call leaves the list, no row, no grey line.
            if (existingIndex < 0)
            {
                return false;
            }

            _items.RemoveAt(existingIndex);
            return true;
        }

        bool isInProgress = StatePresentationMapper.IsInProgress(activity.State);
        if (existingIndex >= 0)
        {
            ActivityItem existing = _items[existingIndex];
            if (activity.State == ActivityState.WaitingForRevit
                && existing.State is ActivityState.Reading or ActivityState.Modifying or ActivityState.Completed or ActivityState.Cancelled or ActivityState.Failed)
            {
                // Ignore a late waiting notification once the call has already started running or finished.
                return false;
            }

            int? progressCurrent = null;
            int? progressTotal = null;
            if (isInProgress)
            {
                if (activity.ProgressTotal is > 0)
                {
                    progressCurrent = activity.ProgressCurrent;
                    progressTotal = activity.ProgressTotal;
                }
                else if (existing.State == activity.State)
                {
                    progressCurrent = existing.ProgressCurrent;
                    progressTotal = existing.ProgressTotal;
                }
            }

            var updated = new ActivityItem(
                activity.CallId,
                activity.Tool,
                activity.State,
                StatePresentationMapper.FromActivityState(activity.State),
                existing.StartedAt,
                activity.Timestamp,
                activity.Duration,
                activity.ErrorCode,
                activity.State == ActivityState.WaitingForRevit ? activity.Cause : null,
                progressCurrent,
                progressTotal);
            _items[existingIndex] = updated;
        }
        else
        {
            int? progressCurrent = isInProgress && activity.ProgressTotal is > 0 ? activity.ProgressCurrent : null;
            int? progressTotal = isInProgress && activity.ProgressTotal is > 0 ? activity.ProgressTotal : null;
            var created = new ActivityItem(
                activity.CallId,
                activity.Tool,
                activity.State,
                StatePresentationMapper.FromActivityState(activity.State),
                activity.Timestamp,
                activity.Timestamp,
                activity.Duration,
                activity.ErrorCode,
                activity.State == ActivityState.WaitingForRevit ? activity.Cause : null,
                progressCurrent,
                progressTotal);
            _items.Insert(0, created);
            while (_items.Count > _maxItems)
            {
                _items.RemoveAt(_items.Count - 1);
            }
        }

        if (activity.State == ActivityState.Failed && ErrorPresentation.IsRealFailure(activity.ErrorCode))
        {
            HasUnreadError = true;
        }

        return true;
    }

    /// <summary>Marks errors as seen (called when the user opens or focuses the BIMproxy panel or window).</summary>
    public void AcknowledgeErrors() => HasUnreadError = false;

    /// <summary>Returns the top recent finished items (up to <paramref name="limit"/>), newest first.</summary>
    /// <param name="limit">Maximum number of items to return.</param>
    /// <returns>Recent finished calls (excludes the currently running action so it is not duplicated under "Now").</returns>
    public IReadOnlyList<ActivityItem> GetCompactRecent(int limit = DefaultCompactLimit)
    {
        if (limit <= 0)
        {
            return Array.Empty<ActivityItem>();
        }

        var result = new List<ActivityItem>(Math.Min(limit, _items.Count));
        for (int i = 0; i < _items.Count && result.Count < limit; i++)
        {
            if (!_items[i].IsActive)
            {
                result.Add(_items[i]);
            }
        }

        return result;
    }

    private int FindIndex(string callId)
    {
        for (int i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].CallId, callId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}
