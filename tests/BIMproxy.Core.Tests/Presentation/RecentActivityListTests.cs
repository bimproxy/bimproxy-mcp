// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class RecentActivityListTests
{
    [Fact]
    public void Tracks_current_action_and_moves_finished_calls_into_compact_recent_five()
    {
        var list = new RecentActivityList();
        DateTimeOffset t0 = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

        for (int i = 1; i <= 7; i++)
        {
            string id = "call-" + i;
            list.Apply(new ActivityEvent(id, "list_levels", ActivityState.Received, t0.AddSeconds(i * 2), null, null));
            list.CurrentAction.Should().NotBeNull();
            list.CurrentAction!.CallId.Should().Be(id);

            list.Apply(new ActivityEvent(id, "list_levels", ActivityState.Completed, t0.AddSeconds((i * 2) + 1), TimeSpan.FromMilliseconds(35), null));
        }

        list.CurrentAction.Should().BeNull();
        IReadOnlyList<ActivityItem> recent = list.GetCompactRecent();
        recent.Should().HaveCount(5);
        recent[0].CallId.Should().Be("call-7");
        recent[4].CallId.Should().Be("call-3");
        recent[0].StartedAt.Should().Be(t0.AddSeconds(14));
    }

    [Fact]
    public void Compact_recent_excludes_currently_running_action()
    {
        var list = new RecentActivityList();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        list.Apply(new ActivityEvent("done-1", "list_levels", ActivityState.Completed, now, TimeSpan.FromMilliseconds(20), null));
        list.Apply(new ActivityEvent("live-1", "list_views", ActivityState.Reading, now.AddSeconds(1), null, null));

        list.CurrentAction!.CallId.Should().Be("live-1");
        IReadOnlyList<ActivityItem> compact = list.GetCompactRecent();
        compact.Should().ContainSingle().Which.CallId.Should().Be("done-1");
    }

    [Fact]
    public void Ignores_late_waiting_notification_after_call_started_or_completed()
    {
        var list = new RecentActivityList();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        list.Apply(new ActivityEvent("c1", "list_levels", ActivityState.Reading, now, null, null));
        bool applied = list.Apply(new ActivityEvent("c1", "list_levels", ActivityState.WaitingForRevit, now.AddMilliseconds(50), null, null, "Dialog_Revit_Options"));

        applied.Should().BeFalse();
        list.CurrentAction!.State.Should().Be(ActivityState.Reading);
        list.NeedsUserItem.Should().BeNull();
    }

    [Fact]
    public void Dialog_waiting_cause_sets_needs_user_and_clears_when_resumed()
    {
        var list = new RecentActivityList();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        list.Apply(new ActivityEvent("c1", "list_levels", ActivityState.WaitingForRevit, now, null, null, "Dialog_Revit_Options"));
        list.NeedsUserItem.Should().NotBeNull();
        list.NeedsUserItem!.Cause.Should().Be("Dialog_Revit_Options");

        list.Apply(new ActivityEvent("c1", "list_levels", ActivityState.WaitingForRevit, now.AddSeconds(1), null, null, RevitStatePolicy.SynchronizingCause));
        list.NeedsUserItem.Should().BeNull();

        list.Apply(new ActivityEvent("c1", "list_levels", ActivityState.Reading, now.AddSeconds(2), null, null));
        list.NeedsUserItem.Should().BeNull();
    }

    [Fact]
    public void Failed_call_sets_unread_error_until_acknowledged()
    {
        var list = new RecentActivityList();
        list.HasUnreadError.Should().BeFalse();

        list.Apply(new ActivityEvent("c1", "list_levels", ActivityState.Failed, DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(5), ErrorCodes.RevitFailure));
        list.HasUnreadError.Should().BeTrue();

        list.AcknowledgeErrors();
        list.HasUnreadError.Should().BeFalse();
    }

    [Fact]
    public void Modifying_progress_is_tracked_and_cleared_on_completion_or_cancellation()
    {
        var list = new RecentActivityList();
        DateTimeOffset t0 = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        list.Apply(new ActivityEvent("w1", "set_parameters", ActivityState.Modifying, t0, null, null));
        list.CurrentAction!.UiState.Should().Be(UiState.Modifying);
        list.CurrentAction.ProgressCurrent.Should().BeNull();
        list.CurrentAction.ProgressTotal.Should().BeNull();

        list.Apply(new ActivityEvent("w1", "set_parameters", ActivityState.Modifying, t0.AddMilliseconds(50), null, null, null, 100, 500));
        list.CurrentAction!.ProgressCurrent.Should().Be(100);
        list.CurrentAction.ProgressTotal.Should().Be(500);

        // Late WaitingForRevit while Modifying is ignored.
        list.Apply(new ActivityEvent("w1", "set_parameters", ActivityState.WaitingForRevit, t0.AddMilliseconds(60), null, null, "Dialog_Test"))
            .Should().BeFalse();
        list.CurrentAction.ProgressCurrent.Should().Be(100);

        list.Apply(new ActivityEvent("w1", "set_parameters", ActivityState.Cancelled, t0.AddMilliseconds(100), TimeSpan.FromMilliseconds(100), ErrorCodes.Cancelled));
        list.CurrentAction.Should().BeNull();
        list.Items[0].UiState.Should().Be(UiState.Cancelled);
        list.Items[0].ProgressCurrent.Should().BeNull();
        list.Items[0].ProgressTotal.Should().BeNull();
    }
}
