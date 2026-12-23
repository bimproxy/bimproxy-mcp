// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>Rules: what the lists hide, the anchor geometry and the pill preference.</summary>
public sealed class OverlayRulesTests
{
    private static ActivityEvent Event(string callId, ActivityState state, string? errorCode = null, string? client = "claude-code", bool isInternal = false, string tool = "create_level") =>
        new(callId, tool, state, DateTimeOffset.UtcNow, null, errorCode, ClientName: client, IsInternal: isInternal);

    private static AuditEntry Entry(string? client, string tool = "list_levels", string? errorCode = null) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        SessionId = "s",
        CallId = "c",
        ClientName = client,
        Tool = tool,
        ToolVersion = 1,
        Risk = "ReadOnly",
        Approval = "direct",
        ErrorCode = errorCode,
        ArgumentsJson = "{}",
        ResponseJson = "{}",
        IsError = false,
        DurationMs = 1,
    };

    [Fact]
    public void The_activity_list_ignores_test_clients_and_internal_calls()
    {
        var list = new RecentActivityList();

        list.Apply(Event("t1", ActivityState.Completed, client: "BIMproxy.Revit.IntegrationTests", tool: "list_levels")).Should().BeFalse();
        list.Apply(Event("t2", ActivityState.Completed, client: "BIMproxy.Revit.IntegrationTests", tool: "create_level")).Should().BeTrue("a write is always listed");
        list.Apply(Event("i1", ActivityState.Completed, isInternal: true)).Should().BeFalse();
        list.Apply(Event("v1", ActivityState.Completed)).Should().BeTrue();

        list.Items.Select(i => i.CallId).Should().BeEquivalentTo(["t2", "v1"]);
    }

    [Theory]
    [InlineData(ErrorCodes.InvalidArguments, false)]
    [InlineData(ErrorCodes.AiAccessOff, false)]
    [InlineData(ErrorCodes.RevitFailure, true)]
    [InlineData(ErrorCodes.Timeout, true)]
    public void Only_real_failures_raise_the_unread_error_dot(string code, bool unread)
    {
        var list = new RecentActivityList();

        list.Apply(Event("c1", ActivityState.Failed, code));

        list.HasUnreadError.Should().Be(unread);
        list.Items[0].ErrorKind.Should().Be(ErrorPresentation.Classify(code));
    }

    [Fact]
    public void A_call_without_error_has_no_error_kind()
    {
        var list = new RecentActivityList();

        list.Apply(Event("c1", ActivityState.Completed));

        list.Items[0].ErrorKind.Should().BeNull();
    }

    [Theory]
    [InlineData("claude-code", "list_levels", true)]
    [InlineData(null, "list_levels", true)]
    [InlineData("BIMproxy.IntegrationTests", "list_levels", false)]
    [InlineData("bimproxy-integration", "list_levels", false)]
    [InlineData("BIMproxy.IntegrationTests", "create_level", true)]
    [InlineData("latest-agent", "list_levels", true)]
    public void The_history_hides_only_reads_of_known_test_clients(string? client, string tool, bool listed)
    {
        HistoryPresenter.IsListedForUser(Entry(client, tool)).Should().Be(listed);
    }

    [Fact]
    public void The_confirm_handshake_is_not_listed_in_the_history_nor_in_the_activity_list()
    {
        HistoryPresenter.IsListedForUser(Entry("claude-code", "create_level", ErrorCodes.ConfirmationRequired)).Should().BeFalse();

        var list = new RecentActivityList();
        list.Apply(Event("h1", ActivityState.Received));
        list.Apply(Event("h1", ActivityState.Failed, ErrorCodes.ConfirmationRequired));

        list.Items.Should().BeEmpty();
        list.HasUnreadError.Should().BeFalse();
    }

    [Fact]
    public void An_approval_carries_the_client_of_the_call_that_asked()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var message = new BIMproxy.Core.Writes.ApprovalRequestMessage("a1", "c1", "create_level", "s", 1, 0, 0, true, "write", null, now, now.AddMinutes(2), "claude-code");

        BIMproxy.Core.Writes.PendingApproval.FromMessage(message).ClientName.Should().Be("claude-code");
        BIMproxy.Core.Writes.PendingApproval.FromMessage(message).UndoInRevit.Should().BeFalse();
        BIMproxy.Core.Writes.PendingApproval.FromMessage(message with { UndoInRevit = true }).UndoInRevit.Should().BeTrue();
        ClientDisplayName.From(null, "Assistant IA").Should().Be("Assistant IA");
    }

    [Fact]
    public void The_overlay_sits_at_the_top_right_of_the_area_with_the_inset()
    {
        (double x, double y) = OverlayPlacement.TopRight(100, 200, 1500, 320, 12);

        x.Should().Be(1500 - 12 - 320);
        y.Should().Be(212);
    }

    [Fact]
    public void The_overlay_never_starts_left_of_a_narrow_area()
    {
        (double x, _) = OverlayPlacement.TopRight(100, 0, 300, 320, 12);

        x.Should().Be(100);
    }

    [Theory]
    [InlineData(0, 0, 1200, 800, true)]
    [InlineData(-32000, -32000, -31840, -31972, false)]
    [InlineData(0, 0, 100, 50, false)]
    public void A_minimized_or_collapsed_area_is_not_usable(int left, int top, int right, int bottom, bool usable)
    {
        OverlayPlacement.IsUsable(left, top, right, bottom).Should().Be(usable);
    }

    [Fact]
    public void The_api_reading_is_used_while_it_is_at_most_two_seconds_old_otherwise_the_fallback()
    {
        DateTimeOffset now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        OverlayPlacement.ChooseSource(null, now).Should().Be(AnchorSource.Fallback);
        OverlayPlacement.ChooseSource(now.AddSeconds(-1), now).Should().Be(AnchorSource.Api);
        OverlayPlacement.ChooseSource(now.AddSeconds(-2), now).Should().Be(AnchorSource.Api);
        OverlayPlacement.ChooseSource(now.AddMilliseconds(-2001), now).Should().Be(AnchorSource.Fallback);
        OverlayPlacement.RibbonHeightDip.Should().Be(160);
    }

    [Fact]
    public void The_overlay_waits_for_a_requested_reading_and_falls_back_only_after_two_seconds()
    {
        DateTimeOffset now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        DateTimeOffset longAgo = now.AddMinutes(-5);

        // First opening: a reading was just requested and there is none yet: wait, never show at the fallback place first.
        OverlayPlacement.Decide(null, now.AddMilliseconds(-50), now).Should().Be(AnchorDecision.Wait);
        OverlayPlacement.Decide(longAgo, now.AddMilliseconds(-1999), now).Should().Be(AnchorDecision.Wait);

        // The reading arrived: use it.
        OverlayPlacement.Decide(now, null, now).Should().Be(AnchorDecision.UseApi);
        OverlayPlacement.Decide(now.AddSeconds(-1), now.AddMilliseconds(-10), now).Should().Be(AnchorDecision.UseApi);

        // Revit is busy: after the 2 s timeout the main window fallback is used.
        OverlayPlacement.Decide(longAgo, now.AddSeconds(-2), now).Should().Be(AnchorDecision.UseFallback);
        OverlayPlacement.Decide(null, now.AddSeconds(-30), now).Should().Be(AnchorDecision.UseFallback);

        // Nothing was requested and nothing is fresh: fallback.
        OverlayPlacement.Decide(longAgo, null, now).Should().Be(AnchorDecision.UseFallback);
    }

    [Fact]
    public void An_old_preferences_file_with_the_pill_switch_still_loads()
    {
        UiPreferences loaded = UiPreferences.Parse("{\"windowWidth\": 1100, \"notificationsEnabled\": false, \"showPill\": false}");

        loaded.WindowWidth.Should().Be(1100);
        loaded.NotificationsEnabled.Should().BeFalse();
        loaded.ToJson().Should().NotContainEquivalentOf("showPill", "the switch is gone and is never written again");
        typeof(UiPreferences).GetProperty("ShowPill").Should().BeNull("a pending set is never hidden: there is no setting");
    }

    [Fact]
    public void The_loader_and_the_overlay_use_the_same_menu_key()
    {
        string root = FindRoot();
        string loader = File.ReadAllText(Path.Combine(root, "src", "BIMproxy.Revit.Loader", "ShowPaneCommand.cs"));
        string controller = File.ReadAllText(Path.Combine(root, "src", "BIMproxy.Revit.UI", "Overlay", "OverlayController.cs"));

        System.Text.RegularExpressions.Regex pattern = new("ToggleMenuKey = \"([A-Za-z.]+)\"");
        string loaderKey = pattern.Match(loader).Groups[1].Value;
        string controllerKey = pattern.Match(controller).Groups[1].Value;

        loaderKey.Should().NotBeEmpty().And.Be(controllerKey);
    }

    private static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root (BIMproxy.slnx) not found.");
    }
}
