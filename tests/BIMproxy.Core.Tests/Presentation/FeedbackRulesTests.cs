// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>Rules: plain reasons in History, one calm pill, neutral undo messages, rail caption.</summary>
public sealed class FeedbackRulesTests
{
    private readonly DateTimeOffset _now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private ActivityEvent Event(string callId, string tool, ActivityState state, string? errorCode = null, int? current = null, int? total = null) =>
        new(callId, tool, state, _now, null, errorCode, ProgressCurrent: current, ProgressTotal: total, ClientName: "claude-code");

    [Theory]
    [InlineData(ErrorCodes.Cancelled, "Reason_Cancelled")]
    [InlineData(ErrorCodes.AiAccessOff, "Reason_Refused")]
    [InlineData(ErrorCodes.ConfirmationDeclined, "Reason_Refused")]
    [InlineData(ErrorCodes.CircuitOpen, "Reason_Refused")]
    [InlineData(ErrorCodes.FolderNotAllowed, "Reason_Refused")]
    [InlineData(ErrorCodes.InvalidArguments, "Reason_RetriedByAi")]
    [InlineData(ErrorCodes.StaleModelVersion, "Reason_RetriedByAi")]
    [InlineData(ErrorCodes.UnknownAlias, "Reason_RetriedByAi")]
    public void A_refused_or_adjusted_call_has_a_plain_reason_key(string code, string key)
    {
        FeedbackRules.ReasonKey(code).Should().Be(key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(ErrorCodes.RevitFailure)]
    [InlineData(ErrorCodes.Timeout)]
    [InlineData(ErrorCodes.UndoConflict)]
    public void A_success_and_a_real_error_have_no_reason_key_so_the_friendly_error_label_is_used(string? code)
    {
        FeedbackRules.ReasonKey(code).Should().BeNull();
    }

    [Theory]
    [InlineData(ErrorCodes.InvalidArguments)]
    [InlineData(ErrorCodes.AiAccessOff)]
    [InlineData(ErrorCodes.Cancelled)]
    [InlineData(ErrorCodes.CircuitOpen)]
    public void The_scheduler_shows_no_pill_for_calls_the_ai_adjusts_or_the_user_refused(string code)
    {
        var scheduler = new OverlayScheduler(() => _now);

        scheduler.OnActivity(Event("c1", "create_level", ActivityState.Received));
        scheduler.OnActivity(Event("c1", "create_level", ActivityState.Failed, code));

        scheduler.Current.Should().BeNull();
    }

    [Fact]
    public void An_undo_conflict_is_information_it_raises_no_red_dot_and_no_failure_pill()
    {
        ErrorPresentation.Classify(ErrorCodes.UndoConflict).Should().Be(ErrorKind.Informational);
        ErrorPresentation.IsRealFailure(ErrorCodes.UndoConflict).Should().BeFalse();

        var scheduler = new OverlayScheduler(() => _now);
        scheduler.OnActivity(Event("u1", "undo_action", ActivityState.Received));
        scheduler.OnActivity(Event("u1", "undo_action", ActivityState.Failed, ErrorCodes.UndoConflict));
        scheduler.Current.Should().BeNull();

        var list = new RecentActivityList();
        list.Apply(Event("u2", "undo_action", ActivityState.Failed, ErrorCodes.UndoConflict));
        list.HasUnreadError.Should().BeFalse();
        list.Items[0].ErrorKind.Should().Be(ErrorKind.Informational);
    }

    [Fact]
    public void The_working_pill_has_no_icon_because_the_progress_line_replaces_it()
    {
        FeedbackRules.PlanPill(OverlayPillKind.Working, null).IconKey.Should().BeNull();
    }

    [Fact]
    public void A_real_error_still_shows_a_failure_pill()
    {
        var scheduler = new OverlayScheduler(() => _now);

        scheduler.OnActivity(Event("c1", "create_level", ActivityState.Received));
        scheduler.OnActivity(Event("c1", "create_level", ActivityState.Failed, ErrorCodes.RevitFailure));

        scheduler.Current!.Kind.Should().Be(OverlayPillKind.Attention);
    }

    [Fact]
    public void The_working_pill_says_bimproxy_is_working_and_has_no_button()
    {
        PillPlan plan = FeedbackRules.PlanPill(OverlayPillKind.Working, null);

        plan.LabelKey.Should().Be("Overlay_Working");
        plan.Action.Should().Be(PillAction.None);
    }

    [Fact]
    public void The_pending_pill_uses_the_check_and_no_link()
    {
        PillPlan plan = FeedbackRules.PlanPill(OverlayPillKind.Pending, null);

        plan.IconKey.Should().Be("Icon.Check");
        plan.Action.Should().Be(PillAction.None);
    }

    [Theory]
    [InlineData(OverlayAttentionReason.Blocked)]
    [InlineData(OverlayAttentionReason.UndoRefused)]
    public void A_blocked_or_refused_set_uses_the_warning_glyph_and_no_link(OverlayAttentionReason reason)
    {
        PillPlan plan = FeedbackRules.PlanPill(OverlayPillKind.Attention, null, reason);

        plan.IconKey.Should().Be("Icon.WarningTriangle");
        plan.Tone.Should().Be(UiTone.Warn);
        plan.Action.Should().Be(PillAction.None);
    }


    [Theory]
    [InlineData(ErrorCodes.RevitFailure)]
    [InlineData(ErrorCodes.UndoConflict)]
    public void Every_failure_pill_says_it_could_not_finish(string errorCode)
    {
        FeedbackRules.PlanPill(OverlayPillKind.Attention, errorCode).LabelKey.Should().Be("Overlay_Failed");
    }
    [Fact]
    public void A_real_error_pill_keeps_the_red_triangle_and_details()
    {
        PillPlan plan = FeedbackRules.PlanPill(OverlayPillKind.Attention, ErrorCodes.RevitFailure);

        plan.IconKey.Should().Be("Icon.WarningTriangle");
        plan.Tone.Should().Be(UiTone.Err);
        plan.Action.Should().Be(PillAction.CallDetails);
    }

    [Fact]
    public void An_undo_conflict_is_information_never_a_warning_or_error()
    {
        PillPlan plan = FeedbackRules.PlanPill(OverlayPillKind.Attention, ErrorCodes.UndoConflict);

        plan.Tone.Should().Be(FeedbackRules.InfoTone).And.NotBe(UiTone.Err).And.NotBe(UiTone.Warn);
        plan.IconKey.Should().Be(FeedbackRules.InfoIconKey).And.NotBe("Icon.WarningTriangle");
        plan.Action.Should().Be(PillAction.CallDetails);
        FeedbackRules.IsUndoConflict(ErrorCodes.UndoConflict).Should().BeTrue();
        FeedbackRules.IsUndoConflict(ErrorCodes.RevitFailure).Should().BeFalse();
    }

    [Fact]
    public void Only_a_failure_keeps_a_link_the_other_pills_have_buttons_or_nothing()
    {
        foreach (OverlayPillKind kind in Enum.GetValues<OverlayPillKind>())
        {
            PillAction action = FeedbackRules.PlanPill(kind, ErrorCodes.RevitFailure).Action;
            action.Should().Be(kind == OverlayPillKind.Attention ? PillAction.CallDetails : PillAction.None);
        }
    }

    [Theory]
    [InlineData(null, null, -1.0)]
    [InlineData(2, null, -1.0)]
    [InlineData(2, 0, -1.0)]
    [InlineData(1, 4, 0.25)]
    [InlineData(9, 4, 1.0)]
    public void The_progress_line_is_determinate_only_when_the_progress_is_known(int? current, int? total, double expected)
    {
        FeedbackRules.ProgressFraction(current, total).Should().Be(expected);
    }

    [Theory]
    [InlineData(true, true, "Rail_Connected")]
    [InlineData(true, false, "Rail_Waiting")]
    [InlineData(false, true, "Rail_Off")]
    [InlineData(false, false, "Rail_Off")]
    public void The_rail_caption_follows_the_switch_and_the_connection(bool enabled, bool connected, string key)
    {
        FeedbackRules.ConnectionCaptionKey(enabled, connected).Should().Be(key);
    }

    [Fact]
    public void New_texts_exist_in_english_and_french_with_the_agreed_wording()
    {
        string english = Path.Combine(FindResources(), "Strings.resx");
        string french = Path.Combine(FindResources(), "Strings.fr.resx");

        Value(english, "Overlay_Working").Should().Be("BIMproxy is working…");
        Value(french, "Overlay_Working").Should().Be("BIMproxy travaille…");
        Value(english, "Overlay_Failed").Should().Be("Couldn't finish");
        Value(french, "Overlay_Failed").Should().Be("Échec de l'opération");
        Value(english, "Overlay_SeeDetails").Should().Be("See details");
        Value(french, "Overlay_SeeDetails").Should().Be("Voir les détails");
        Value(english, "Reason_Cancelled").Should().Be("Cancelled");
        Value(french, "Reason_Cancelled").Should().Be("Annulé");
        Value(english, "Reason_Refused").Should().Be("Refused");
        Value(french, "Reason_Refused").Should().Be("Refusé");
        Value(english, "Reason_RetriedByAi").Should().Be("Retried by the AI");
        Value(french, "Reason_RetriedByAi").Should().Be("Corrigé par l'IA");
        Value(english, "Error_undo_conflict").Should().Be("This action can no longer be undone from BIMproxy.");
        Value(french, "Error_undo_conflict").Should().Be("Cette action ne peut plus être annulée depuis BIMproxy.");
        Value(english, "History_UndoFailed").Should().Be("This action can no longer be undone from BIMproxy.");
        Value(french, "History_UndoFailed").Should().Be("Cette action ne peut plus être annulée depuis BIMproxy.");
        Value(english, "Approval_NotReversible").Should().Be("Cannot be undone from BIMproxy");
        Value(english, "Approval_UndoInRevit").Should().Be("Undo with Ctrl+Z in Revit");
        Value(french, "Approval_NotReversible").Should().Be("Non annulable depuis BIMproxy");
        Value(french, "Approval_UndoInRevit").Should().Be("Annulable avec Ctrl+Z dans Revit");
        Value(english, FeedbackRules.UndoNoteKey).Should().Be("Revit's own Undo (Ctrl+Z) still works if needed.");
        Value(french, FeedbackRules.UndoNoteKey).Should().Be("L'annulation de Revit (Ctrl+Z) reste possible si besoin.");
        Value(english, "Rail_Title").Should().Be("AI access");
        Value(french, "Rail_Title").Should().Be("Accès IA");
        Value(english, "Rail_Connected").Should().Be("Connected");
        Value(french, "Rail_Connected").Should().Be("Connecté");
        Value(english, "Rail_Waiting").Should().Be("Waiting for the AI");
        Value(french, "Rail_Waiting").Should().Be("En attente de l'IA");
        Value(english, "Rail_Off").Should().Be("Off");
        Value(french, "Rail_Off").Should().Be("Désactivé");
    }

    [Fact]
    public void English_and_french_resources_have_the_same_keys()
    {
        string[] english = Keys(Path.Combine(FindResources(), "Strings.resx"));
        string[] french = Keys(Path.Combine(FindResources(), "Strings.fr.resx"));

        english.Except(french).Should().BeEmpty("every English key has a French text");
        french.Except(english).Should().BeEmpty("every French key has an English text");
    }

    private static string Value(string path, string key) =>
        (string)XDocument.Load(path).Root!.Elements("data").Single(e => (string?)e.Attribute("name") == key).Element("value")!;

    private static string[] Keys(string path) =>
        XDocument.Load(path).Root!.Elements("data").Select(e => (string)e.Attribute("name")!).ToArray();

    private static string FindResources()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "src", "BIMproxy.Revit.UI", "Resources");
    }
}
