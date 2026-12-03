// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class StatePresentationTests
{
    [Fact]
    public void Every_activity_state_maps_to_valid_presentation_metadata()
    {
        foreach (ActivityState state in Enum.GetValues<ActivityState>())
        {
            UiState uiState = StatePresentationMapper.FromActivityState(state);
            StatePresentation presentation = StatePresentationMapper.Describe(uiState);

            presentation.State.Should().Be(uiState);
            presentation.LabelKey.Should().StartWith("State_");
            presentation.IconKey.Should().StartWith("Icon.");
        }
    }

    [Fact]
    public void All_twelve_ui_states_have_distinct_label_keys_and_expected_tones()
    {
        UiState[] allStates = Enum.GetValues<UiState>();
        allStates.Should().HaveCount(12);

        List<StatePresentation> descriptions = allStates.Select(StatePresentationMapper.Describe).ToList();
        descriptions.Select(d => d.LabelKey).Should().OnlyHaveUniqueItems();
        descriptions.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.IconKey));

        StatePresentationMapper.Describe(UiState.Disconnected).Tone.Should().Be(UiTone.Neutral);
        StatePresentationMapper.Describe(UiState.Ready).Tone.Should().Be(UiTone.Ok);
        StatePresentationMapper.Describe(UiState.RequestReceived).Tone.Should().Be(UiTone.Accent);
        StatePresentationMapper.Describe(UiState.Queued).Tone.Should().Be(UiTone.Warn);
        StatePresentationMapper.Describe(UiState.Reading).Tone.Should().Be(UiTone.Accent);
        StatePresentationMapper.Describe(UiState.Modifying).Tone.Should().Be(UiTone.Accent);
        StatePresentationMapper.Describe(UiState.Regenerating).Tone.Should().Be(UiTone.Accent);
        StatePresentationMapper.Describe(UiState.Capturing).Tone.Should().Be(UiTone.Accent);
        StatePresentationMapper.Describe(UiState.ConfirmationNeeded).Tone.Should().Be(UiTone.Warn);
        StatePresentationMapper.Describe(UiState.ConfirmationNeeded).IsAssertive.Should().BeTrue();
        StatePresentationMapper.Describe(UiState.Completed).Tone.Should().Be(UiTone.Ok);
        StatePresentationMapper.Describe(UiState.Cancelled).Tone.Should().Be(UiTone.Neutral);
        StatePresentationMapper.Describe(UiState.Error).Tone.Should().Be(UiTone.Err);
        StatePresentationMapper.Describe(UiState.Error).IsAssertive.Should().BeTrue();
    }

    [Theory]
    [InlineData(ActivityState.Received, UiState.RequestReceived)]
    [InlineData(ActivityState.Queued, UiState.Queued)]
    [InlineData(ActivityState.WaitingForRevit, UiState.Queued)]
    [InlineData(ActivityState.Reading, UiState.Reading)]
    [InlineData(ActivityState.Modifying, UiState.Modifying)]
    [InlineData(ActivityState.Completed, UiState.Completed)]
    [InlineData(ActivityState.Cancelled, UiState.Cancelled)]
    [InlineData(ActivityState.Failed, UiState.Error)]
    public void Activity_state_mapping_matches_ui_design(ActivityState input, UiState expected)
    {
        StatePresentationMapper.FromActivityState(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("Dialog_Revit_Options", true)]
    [InlineData("TaskDialog", true)]
    [InlineData("MessageBox", true)]
    [InlineData(RevitStatePolicy.DefaultBusyCause, false)]
    [InlineData(RevitStatePolicy.SynchronizingCause, false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Waiting_for_revit_detects_user_actionable_dialog_causes(string? cause, bool expectedNeedsUser)
    {
        var ev = new ActivityEvent("c1", "list_levels", ActivityState.WaitingForRevit, DateTimeOffset.UtcNow, null, null, cause);

        StatePresentationMapper.NeedsUserAction(ev).Should().Be(expectedNeedsUser);
        StatePresentationMapper.GetWaitingActionKey(cause).Should().Be(expectedNeedsUser ? StatePresentationMapper.CloseDialogActionKey : null);
    }

    [Theory]
    [InlineData(ConnectionState.Disconnected, null, false, false, RibbonBadgeKind.None)]
    [InlineData(ConnectionState.Ready, null, false, false, RibbonBadgeKind.Ok)]
    [InlineData(ConnectionState.Ready, UiState.Reading, false, false, RibbonBadgeKind.Accent)]
    [InlineData(ConnectionState.Ready, UiState.Queued, false, false, RibbonBadgeKind.Warn)]
    [InlineData(ConnectionState.Ready, UiState.Reading, true, false, RibbonBadgeKind.Warn)]
    [InlineData(ConnectionState.Ready, null, false, true, RibbonBadgeKind.Err)]
    [InlineData(ConnectionState.Disconnected, null, false, true, RibbonBadgeKind.Err)]
    public void Ribbon_badge_follows_state_priority(
        ConnectionState connection,
        UiState? active,
        bool needsUser,
        bool unreadError,
        RibbonBadgeKind expected)
    {
        StatePresentationMapper.ResolveRibbonBadge(connection, active, needsUser, unreadError).Should().Be(expected);
    }

    [Fact]
    public void Tool_label_catalog_maps_known_tools_and_formats_unknown_fallbacks()
    {
        ToolLabelCatalog.GetPastLabelKey("list_levels").Should().Be("ToolPast_list_levels");
        ToolLabelCatalog.GetActiveLabelKey("list_levels").Should().Be("ToolActive_list_levels");
        ToolLabelCatalog.GetPastLabelKey("future_custom_tool").Should().BeNull();
        ToolLabelCatalog.FormatFallback("future_custom_tool").Should().Be("Future custom tool");
    }
}
