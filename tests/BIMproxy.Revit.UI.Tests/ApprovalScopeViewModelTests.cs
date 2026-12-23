// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.UI.Tests;

/// <summary>The scope choice of the deletion card: the number shows only with "more than", and choosing it keeps the other switches.</summary>
public sealed class ApprovalScopeViewModelTests
{
    [Theory]
    [InlineData(1, ApprovalDestructiveScope.All)]
    [InlineData(0, ApprovalDestructiveScope.NeedsHuman)]
    public void Choosing_the_scope_persists_it_and_keeps_the_switches(int index, ApprovalDestructiveScope expected)
    {
        WithEnglish(state =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true);
            vm.ApprovalModeWrite = false;
            vm.ApprovalModeScript = false;

            // Start from the other value so that the choice is a real change.
            vm.ApprovalDestructiveScopeIndex = index == 1 ? 0 : 1;
            vm.ApprovalDestructiveScopeIndex = index;

            ApprovalModeSettings saved = BimproxySettings.Load(Path.Combine(state, "settings.json"), out _).EffectiveApprovalMode;
            saved.DestructiveScope.Should().Be(expected);
            saved.Enabled.Should().BeTrue();
            saved.Write.Should().BeFalse();
            saved.Destructive.Should().BeTrue();
            saved.Script.Should().BeFalse();
        });
    }

    [Fact]
    public void The_deletion_number_is_shown_only_with_more_than_and_typing_it_saves_it()
    {
        WithEnglish(state =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true);
            vm.IsDeleteLimitUsed.Should().BeTrue();
            vm.MaxDeleteThresholdText = "10";
            BimproxySettings.Load(Path.Combine(state, "settings.json"), out _).EffectiveThresholds.MaxDeleteWithoutConfirm.Should().Be(10);

            vm.ApprovalDestructiveScopeIndex = 1;
            vm.IsDeleteLimitUsed.Should().BeFalse("every deletion waits for a click");

            vm.ApprovalDestructiveScopeIndex = 0;
            vm.MaxDeleteThresholdText.Should().Be("10", "the number is kept");
        });
    }

    [Fact]
    public void A_deletion_card_says_that_revit_can_undo_it_and_a_file_card_does_not()
    {
        WithEnglish(state =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true);
            var cards = new ApprovalStateMachine();
            vm.AttachApprovals(cards, new Responder());
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var deletion = new PendingApproval("a1", "c1", "delete_elements", "s", 0, 0, 1, false, "destructive", null, now, now.AddMinutes(2)) { UndoInRevit = true };

            cards.Submit(deletion);
            vm.PendingApprovalMeta.Should().StartWith("Undo with Ctrl+Z in Revit · ");

            cards.Submit(deletion with { Tool = "save_document", DeleteCount = 0, UndoInRevit = false });
            vm.PendingApprovalMeta.Should().StartWith("Cannot be undone from BIMproxy · ");
        });
    }

    [Fact]
    public void The_focus_ring_shows_after_a_key_and_hides_after_a_click()
    {
        StaThread.Run(() =>
        {
            var root = new System.Windows.Controls.Border();
            BIMproxy.Revit.UI.Controls.FocusRing.Follow(root);
            using var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("focus-ring") { WindowStyle = 0 }) { RootVisual = root };

            root.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Tab) { RoutedEvent = System.Windows.UIElement.PreviewKeyDownEvent });
            BIMproxy.Revit.UI.Controls.FocusRing.State.IsVisible.Should().BeTrue();

            root.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.UIElement.PreviewMouseDownEvent });
            BIMproxy.Revit.UI.Controls.FocusRing.State.IsVisible.Should().BeFalse();
        });
    }

    [Fact]
    public void A_refused_deletion_is_never_listed_as_done()
    {
        WithEnglish(state =>
        {
            var feed = new ActivityFeed();
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true, feed: feed);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            feed.Publish(new ActivityEvent("c1", "delete_elements", ActivityState.Completed, now, TimeSpan.FromSeconds(1), null));
            feed.Publish(new ActivityEvent("c2", "delete_elements", ActivityState.Failed, now.AddSeconds(1), TimeSpan.FromSeconds(1), "confirmation_declined"));
            WaitFor(() => vm.RecentItems.Count == 2);

            vm.RecentItems.Should().ContainSingle(i => i.CallId == "c1").Which.PrimaryText.Should().Be("Deleted elements");
            vm.RecentItems.Should().ContainSingle(i => i.CallId == "c2").Which.PrimaryText.Should().Be("Not done: Deleted elements");
        });
    }

    [Fact]
    public void Another_switch_keeps_the_chosen_scope()
    {
        WithEnglish(state =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true);
            vm.ApprovalDestructiveScopeIndex = 1;
            vm.ApprovalModeScript = false;

            BimproxySettings.Load(Path.Combine(state, "settings.json"), out _).EffectiveApprovalMode.DestructiveScope
                .Should().Be(ApprovalDestructiveScope.All);
        });
    }

    [Fact]
    public void Without_cards_one_line_gives_the_numbers_and_with_cards_none_is_needed()
    {
        WithEnglish(state =>
        {
            var vm = PanelFixture.Create(state, PrivacyLevel.Protected, approvalMode: true);
            vm.SettingsApprovalFooter.Should().BeEmpty("the numbers are on the rows");

            vm.ApprovalModeEnabled = false;
            vm.SettingsApprovalFooter.Should().Be("Without a card, the AI asks you in the conversation above 20 deletions or 200 changes.");

            vm.MaxDeleteThresholdText = "10";
            vm.SettingsApprovalFooter.Should().Contain("above 10 deletions");
        });
    }

    /// <summary>Runs the dispatcher until the batched activity has reached the view model (5 s at most).</summary>
    private static void WaitFor(Func<bool> done)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        DateTime end = DateTime.UtcNow.AddSeconds(5);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => frame.Continue = !done() && DateTime.UtcNow < end;
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    private sealed class Responder : IApprovalResponder
    {
        public System.Threading.Tasks.Task<bool> DecideAsync(string approvalId, bool approved, System.Threading.CancellationToken cancellationToken) =>
            System.Threading.Tasks.Task.FromResult(true);
    }

    private static void WithEnglish(Action<string> body)
    {
        string state = Path.Combine(Path.GetTempPath(), "bimproxy-ui-tests", Guid.NewGuid().ToString("N"));
        StaThread.Run(() => body(state));
    }
}
