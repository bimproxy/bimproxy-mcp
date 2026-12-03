// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class OverlaySchedulerTests
{
    private DateTimeOffset _now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private OverlayScheduler Create() => new(() => _now);

    private void Advance(double milliseconds) => _now = _now.AddMilliseconds(milliseconds);

    private ActivityEvent Event(string callId, string tool, ActivityState state, string? errorCode = null, string? client = "claude-code", int? current = null, int? total = null) =>
        new(callId, tool, state, _now, null, errorCode, ProgressCurrent: current, ProgressTotal: total, ClientName: client);

    [Fact]
    public void A_fast_read_never_shows_anything()
    {
        OverlayScheduler queue = Create();

        queue.OnActivity(Event("r1", "list_levels", ActivityState.Received));
        queue.OnActivity(Event("r1", "list_levels", ActivityState.Reading));
        Advance(120);
        queue.Current.Should().BeNull("a read under 400 ms never flickers");
        queue.OnActivity(Event("r1", "list_levels", ActivityState.Completed));

        queue.Current.Should().BeNull("a finished read is silent");
        queue.Top.Should().Be(OverlayTop.None);
        queue.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void The_working_pill_appears_only_after_400_ms()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Received));
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));

        Advance(399);
        queue.Current.Should().BeNull();

        Advance(1);
        OverlayPill? pill = queue.Current;
        pill.Should().NotBeNull();
        pill!.Kind.Should().Be(OverlayPillKind.Working);
        pill.Tool.Should().Be("create_level");
        queue.Top.Should().Be(OverlayTop.Working);
    }

    [Fact]
    public void A_long_read_shows_working_but_no_done_pill()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("r1", "get_model_overview", ActivityState.Reading));
        Advance(600);

        queue.Current!.Kind.Should().Be(OverlayPillKind.Working);

        queue.OnActivity(Event("r1", "get_model_overview", ActivityState.Completed));
        queue.Current.Should().BeNull("pure reads finish silently");
    }

    [Fact]
    public void A_write_ends_with_a_done_pill_for_four_seconds()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        Advance(50);
        queue.OnActivity(Event("w1", "create_level", ActivityState.Completed));

        OverlayPill? done = queue.Current;
        done.Should().NotBeNull();
        done!.Kind.Should().Be(OverlayPillKind.Done);
        done.CallId.Should().Be("w1");

        Advance(3999);
        queue.Current.Should().NotBeNull();
        Advance(1);
        queue.Current.Should().BeNull("the done pill stays 4 s");
    }

    [Fact]
    public void Hovering_pauses_the_done_timer_and_gives_the_time_back()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        queue.OnActivity(Event("w1", "create_level", ActivityState.Completed));
        Advance(3000);

        queue.SetHovered(true);
        queue.IsHovered.Should().BeTrue();
        Advance(60_000);
        queue.Current.Should().NotBeNull("the pointer is over the pill: it stays");

        queue.SetHovered(false);
        Advance(999);
        queue.Current.Should().NotBeNull("one second of the four was left");
        Advance(1);
        queue.Current.Should().BeNull();
    }

    [Fact]
    public void A_newer_done_replaces_an_older_one()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        queue.OnActivity(Event("w1", "create_level", ActivityState.Completed));
        Advance(1000);
        queue.OnActivity(Event("w2", "create_grid", ActivityState.Modifying));
        queue.OnActivity(Event("w2", "create_grid", ActivityState.Completed));

        queue.Current!.CallId.Should().Be("w2");
        Advance(3999);
        queue.Current.Should().NotBeNull("the newer pill restarted the 4 s");
    }

    [Fact]
    public void A_real_failure_shows_for_six_seconds_and_wins_over_working_and_done()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        queue.OnActivity(Event("w1", "create_level", ActivityState.Completed));
        queue.OnActivity(Event("w2", "create_wall", ActivityState.Modifying));
        Advance(500);
        queue.Current!.Kind.Should().Be(OverlayPillKind.Working);

        queue.OnActivity(Event("w2", "create_wall", ActivityState.Failed, ErrorCodes.RevitFailure));
        OverlayPill failed = queue.Current!;
        failed.Kind.Should().Be(OverlayPillKind.Failed);
        failed.ErrorCode.Should().Be(ErrorCodes.RevitFailure);
        queue.Top.Should().Be(OverlayTop.Failed);

        Advance(5999);
        queue.Current!.Kind.Should().Be(OverlayPillKind.Failed);
        Advance(1);
        queue.Current.Should().BeNull("the failure is over and the older done pill expired long ago");
    }

    [Theory]
    [InlineData(ErrorCodes.InvalidArguments)]
    [InlineData(ErrorCodes.ToolNotFound)]
    [InlineData(ErrorCodes.StaleModelVersion)]
    [InlineData(ErrorCodes.AiAccessOff)]
    [InlineData(ErrorCodes.CircuitOpen)]
    [InlineData(ErrorCodes.ConfirmationDeclined)]
    public void Ai_adjusted_and_refused_calls_never_show_a_pill(string code)
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("c1", "create_level", ActivityState.Received));
        Advance(700);
        queue.OnActivity(Event("c1", "create_level", ActivityState.Failed, code));

        queue.Current.Should().BeNull();
        queue.Top.Should().Be(OverlayTop.None);
    }

    [Fact]
    public void Priority_is_approval_then_failure_then_working_then_done()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        queue.OnActivity(Event("w1", "create_level", ActivityState.Completed));
        queue.Top.Should().Be(OverlayTop.Done);

        queue.OnActivity(Event("w2", "create_wall", ActivityState.Modifying));
        Advance(450);
        queue.Top.Should().Be(OverlayTop.Working);

        queue.OnActivity(Event("w2", "create_wall", ActivityState.Failed, ErrorCodes.RevitFailure));
        queue.Top.Should().Be(OverlayTop.Failed);

        queue.PendingApprovals = 1;
        queue.Top.Should().Be(OverlayTop.Approval);
        queue.IsBusy.Should().BeTrue();
    }

    [Fact]
    public void A_batch_shows_one_pill_with_its_progress_and_one_done()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("b1", OverlayScheduler.BatchTool, ActivityState.Modifying, current: 0, total: 12));
        Advance(500);
        queue.OnActivity(Event("b1", OverlayScheduler.BatchTool, ActivityState.Modifying, current: 5, total: 12));

        OverlayPill working = queue.Current!;
        working.Kind.Should().Be(OverlayPillKind.Working);
        working.IsBatch.Should().BeTrue();
        working.ProgressCurrent.Should().Be(5);
        working.ProgressTotal.Should().Be(12);

        queue.OnActivity(Event("b1", OverlayScheduler.BatchTool, ActivityState.Completed));
        OverlayPill done = queue.Current!;
        done.Kind.Should().Be(OverlayPillKind.Done);
        done.IsBatch.Should().BeTrue();
    }

    [Fact]
    public void The_most_recent_write_is_the_one_shown_while_several_calls_run()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("r1", "list_levels", ActivityState.Reading));
        Advance(100);
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        Advance(100);
        queue.OnActivity(Event("w2", "create_grid", ActivityState.Modifying));
        Advance(500);

        queue.Current!.CallId.Should().Be("w2");
    }

    [Fact]
    public void Test_clients_and_internal_calls_never_reach_the_pill()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("t1", "list_levels", ActivityState.Reading, client: "BIMproxy.Revit.IntegrationTests"));
        queue.OnActivity(new ActivityEvent("i1", "list_documents", ActivityState.Reading, _now, null, null, ClientName: "claude-code", IsInternal: true));
        Advance(2000);

        queue.Current.Should().BeNull();
        queue.IsBusy.Should().BeFalse();

        queue.OnActivity(Event("t1", "list_levels", ActivityState.Completed, client: "BIMproxy.Revit.IntegrationTests"));
        queue.Current.Should().BeNull();
    }

    [Fact]
    public void A_write_of_a_test_client_is_shown_like_any_other_write()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("t2", "create_level", ActivityState.Modifying, client: "BIMproxy.Revit.IntegrationTests"));
        queue.OnActivity(Event("t2", "create_level", ActivityState.Completed, client: "BIMproxy.Revit.IntegrationTests"));

        queue.Current!.Kind.Should().Be(OverlayPillKind.Done);
    }

    [Fact]
    public void The_confirm_handshake_is_neither_an_error_nor_a_pill()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("h1", "create_level", ActivityState.Received));
        queue.OnActivity(Event("h1", "create_level", ActivityState.Failed, ErrorCodes.ConfirmationRequired));

        queue.Current.Should().BeNull();
        queue.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void A_cancelled_call_leaves_no_pill()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        Advance(600);
        queue.Current.Should().NotBeNull();

        queue.OnActivity(Event("w1", "create_level", ActivityState.Cancelled, ErrorCodes.Cancelled));

        queue.Current.Should().BeNull();
    }

    [Fact]
    public void Dismiss_removes_the_done_and_failure_pills_at_once()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        queue.OnActivity(Event("w1", "create_level", ActivityState.Completed));

        queue.Dismiss();

        queue.Current.Should().BeNull();
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(3, 3, 0)]
    [InlineData(4, 3, 1)]
    [InlineData(10, 3, 7)]
    public void Approval_cards_stack_three_then_count_the_rest(int pending, int visible, int more)
    {
        OverlayScheduler.StackApprovals(pending).Should().Be((visible, more));
    }
}
