// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class OverlaySchedulerTests
{
    private DateTimeOffset _now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private OverlayScheduler Create() => new(() => _now);

    private void Advance(double milliseconds) => _now = _now.AddMilliseconds(milliseconds);

    private static PendingSnapshot Set(string documentId, int count, bool canUndoAll = true) =>
        new(documentId, count, [], canUndoAll);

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
    public void A_long_read_shows_working_and_ends_silently()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("r1", "get_model_overview", ActivityState.Reading));
        Advance(600);

        queue.Current!.Kind.Should().Be(OverlayPillKind.Working);

        queue.OnActivity(Event("r1", "get_model_overview", ActivityState.Completed));
        queue.Current.Should().BeNull("pure reads finish silently");
    }

    [Fact]
    public void A_write_that_succeeds_shows_nothing_by_itself()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        Advance(50);
        queue.OnActivity(Event("w1", "create_level", ActivityState.Completed));

        queue.Current.Should().BeNull("the pending set speaks for a write, not the write");
        queue.Top.Should().Be(OverlayTop.None);
        queue.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void A_non_empty_set_shows_pending_with_its_count_and_stays_until_the_user_chooses()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 12));

        OverlayPill pill = queue.Current!;
        pill.Kind.Should().Be(OverlayPillKind.Pending);
        pill.ElementCount.Should().Be(12);
        queue.Top.Should().Be(OverlayTop.Pending);

        Advance(3_600_000);
        queue.Current!.Kind.Should().Be(OverlayPillKind.Pending, "no timer keeps or undoes by itself");
        queue.IsBusy.Should().BeTrue();
    }

    [Fact]
    public void An_empty_set_hides_the_pill()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 3));
        queue.Current.Should().NotBeNull();

        queue.SetPending(Set("doc-a", 0));
        queue.Current.Should().BeNull();

        queue.SetPending(Set("doc-a", 3));
        queue.SetPending(null);
        queue.Current.Should().BeNull();
    }

    [Fact]
    public void Another_active_document_replaces_the_set_that_is_shown()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 12));
        queue.SetPending(Set("doc-b", 2));

        queue.Current!.ElementCount.Should().Be(2);

        queue.SetPending(null);
        queue.Current.Should().BeNull("the other document has nothing pending");
    }

    [Fact]
    public void A_real_failure_shows_for_six_seconds_wins_over_working_and_pending_then_the_pill_returns_to_pending()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 5));
        queue.OnActivity(Event("w2", "create_wall", ActivityState.Modifying));
        Advance(500);
        queue.Current!.Kind.Should().Be(OverlayPillKind.Working);

        queue.OnActivity(Event("w2", "create_wall", ActivityState.Failed, ErrorCodes.RevitFailure));
        OverlayPill failed = queue.Current!;
        failed.Kind.Should().Be(OverlayPillKind.Attention);
        failed.Reason.Should().Be(OverlayAttentionReason.Failed);
        failed.ErrorCode.Should().Be(ErrorCodes.RevitFailure);
        queue.Top.Should().Be(OverlayTop.Attention);

        Advance(5999);
        queue.Current!.Kind.Should().Be(OverlayPillKind.Attention);
        Advance(1);
        queue.Current!.Kind.Should().Be(OverlayPillKind.Pending, "the failure is over and the set is still there");
        queue.Current.ElementCount.Should().Be(5);
    }

    [Fact]
    public void A_failure_with_nothing_pending_shows_nothing_afterwards()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w2", "create_wall", ActivityState.Modifying));
        queue.OnActivity(Event("w2", "create_wall", ActivityState.Failed, ErrorCodes.RevitFailure));
        Advance(6000);

        queue.Current.Should().BeNull();
    }

    [Fact]
    public void Hovering_pauses_the_failure_timer_and_gives_the_time_back()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_wall", ActivityState.Modifying));
        queue.OnActivity(Event("w1", "create_wall", ActivityState.Failed, ErrorCodes.RevitFailure));
        Advance(5000);

        queue.SetHovered(true);
        queue.IsHovered.Should().BeTrue();
        Advance(60_000);
        queue.Current.Should().NotBeNull("the pointer is over the pill: it stays");

        queue.SetHovered(false);
        Advance(999);
        queue.Current.Should().NotBeNull("one second of the six was left");
        Advance(1);
        queue.Current.Should().BeNull();
    }

    [Fact]
    public void A_blocked_set_shows_attention_with_keep_only_for_as_long_as_it_exists()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 4, canUndoAll: false));

        OverlayPill pill = queue.Current!;
        pill.Kind.Should().Be(OverlayPillKind.Attention);
        pill.Reason.Should().Be(OverlayAttentionReason.Blocked);
        PillText text = PendingPillText.Describe(pill, liveViewEnabled: true, workshared: false);
        text.ShowKeep.Should().BeTrue();
        text.ShowUndoAll.Should().BeFalse("an Undo all that would be refused is never shown");
        text.LabelKey.Should().Be("Overlay_Blocked");

        Advance(3_600_000);
        queue.Current!.Reason.Should().Be(OverlayAttentionReason.Blocked);

        queue.SetPending(null);
        queue.Current.Should().BeNull();
    }

    [Fact]
    public void Undo_all_in_progress_is_working_without_buttons_and_success_leaves_nothing()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 4));

        queue.BeginUndoAll();
        OverlayPill working = queue.Current!;
        working.Kind.Should().Be(OverlayPillKind.Working);
        working.IsUndoingAll.Should().BeTrue();
        PillText text = PendingPillText.Describe(working, liveViewEnabled: true, workshared: false);
        text.LabelKey.Should().Be("Overlay_UndoingAll");
        text.ShowKeep.Should().BeFalse();
        text.ShowUndoAll.Should().BeFalse("a second click is impossible");
        text.ShowDetails.Should().BeFalse();

        queue.SetPending(null);
        queue.EndUndoAll(refused: false);
        queue.Current.Should().BeNull();
    }

    [Fact]
    public void A_refused_undo_all_says_so_with_keep_until_the_set_changes()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 4));
        queue.BeginUndoAll();
        queue.EndUndoAll(refused: true);

        OverlayPill pill = queue.Current!;
        pill.Kind.Should().Be(OverlayPillKind.Attention);
        pill.Reason.Should().Be(OverlayAttentionReason.UndoRefused);
        PillText text = PendingPillText.Describe(pill, liveViewEnabled: true, workshared: false);
        text.LabelKey.Should().Be("Overlay_UndoRefused");
        text.ShowKeep.Should().BeTrue();
        text.ShowUndoAll.Should().BeFalse();

        queue.SetPending(Set("doc-a", 5));
        queue.Current!.Kind.Should().Be(OverlayPillKind.Pending, "the next change of the set returns to the normal rule");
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
    public void Priority_is_approval_then_failure_then_working_then_pending_or_blocked()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 3));
        queue.Top.Should().Be(OverlayTop.Pending);

        queue.SetPending(Set("doc-a", 3, canUndoAll: false));
        queue.Top.Should().Be(OverlayTop.Attention, "a blocked set is an attention pill at the lowest priority");
        queue.Current!.Reason.Should().Be(OverlayAttentionReason.Blocked);

        queue.OnActivity(Event("w2", "create_wall", ActivityState.Modifying));
        Advance(450);
        queue.Top.Should().Be(OverlayTop.Working, "working wins over the pending set, blocked or not");

        queue.OnActivity(Event("w2", "create_wall", ActivityState.Failed, ErrorCodes.RevitFailure));
        queue.Top.Should().Be(OverlayTop.Attention);
        queue.Current!.Reason.Should().Be(OverlayAttentionReason.Failed, "a failure wins over the blocked set");

        queue.PendingApprovals = 1;
        queue.Top.Should().Be(OverlayTop.Approval);
        queue.IsBusy.Should().BeTrue();
    }

    [Fact]
    public void Undo_all_in_progress_wins_over_a_running_call_and_a_failure_wins_over_undo_all()
    {
        OverlayScheduler queue = Create();
        queue.SetPending(Set("doc-a", 3));
        queue.OnActivity(Event("w1", "create_wall", ActivityState.Modifying));
        Advance(500);
        queue.BeginUndoAll();
        queue.Current!.IsUndoingAll.Should().BeTrue();

        queue.OnActivity(Event("w1", "create_wall", ActivityState.Failed, ErrorCodes.RevitFailure));
        queue.Current!.Kind.Should().Be(OverlayPillKind.Attention);
    }

    [Fact]
    public void A_batch_shows_one_pill_with_its_progress_and_nothing_when_it_ends()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("b1", ExecuteBatchTool.Name, ActivityState.Modifying, current: 0, total: 12));
        Advance(500);
        queue.OnActivity(Event("b1", ExecuteBatchTool.Name, ActivityState.Modifying, current: 5, total: 12));

        OverlayPill working = queue.Current!;
        working.Kind.Should().Be(OverlayPillKind.Working);
        working.IsBatch.Should().BeTrue();
        working.ProgressCurrent.Should().Be(5);
        working.ProgressTotal.Should().Be(12);

        queue.OnActivity(Event("b1", ExecuteBatchTool.Name, ActivityState.Completed));
        queue.Current.Should().BeNull();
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
        Advance(500);

        queue.Current!.Kind.Should().Be(OverlayPillKind.Working);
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
    public void Dismiss_removes_the_failure_pill_at_once()
    {
        OverlayScheduler queue = Create();
        queue.OnActivity(Event("w1", "create_level", ActivityState.Modifying));
        queue.OnActivity(Event("w1", "create_level", ActivityState.Failed, ErrorCodes.RevitFailure));
        queue.Current.Should().NotBeNull();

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
