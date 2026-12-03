// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Windows.Input;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>Menu flyout and floating pill part of the view model: labels, commands and the calls the overlay needs.</summary>
public sealed partial class PanelViewModel
{
    private ICommand? _openActivityCommand;
    private ICommand? _openSettingsCommand;

    /// <summary>Gets or sets whether the floating pill is shown (persisted in <c>ui.json</c>). Off keeps only the ribbon dot and approvals.</summary>
    public bool ShowPill
    {
        get => _preferences.ShowPill;
        set
        {
            if (_preferences.ShowPill != value)
            {
                _preferences = _preferences with { ShowPill = value };
                _ = _preferences.TrySave(_preferencesPath);
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Gets the Settings label of the pill switch.</summary>
    public string SettingsPillLabel => UiStrings.Get("Settings_PillLabel");

    /// <summary>Gets the Settings description of the pill switch.</summary>
    public string SettingsPillDescription => UiStrings.Get("Settings_PillDescription");

    /// <summary>Gets the title of the menu header: the connected client, or the product name.</summary>
    public string MenuTitle => _connectionState == ConnectionState.Ready ? ClientNameLabel : AppName;

    /// <summary>Gets the one-line state of the menu header.</summary>
    public string MenuStateLine
    {
        get
        {
            if (!_accessGate.IsEnabled)
            {
                return UiStrings.Get("Menu_StatePaused");
            }

            return _connectionState == ConnectionState.Ready
                ? UiStrings.Get("Menu_StateConnected")
                : UiStrings.Get("Menu_StateWaiting");
        }
    }

    /// <summary>Gets the label of the connection switch at the bottom of the window rail.</summary>
    public string RailConnectionTitle => UiStrings.Get("Rail_Title");

    /// <summary>Gets the caption under the rail switch: connected, waiting or off (never an error wording).</summary>
    public string RailConnectionCaption =>
        UiStrings.Get(FeedbackRules.ConnectionCaptionKey(_accessGate.IsEnabled, _connectionState == ConnectionState.Ready));

    /// <summary>Gets the label of the AI access row.</summary>
    public string MenuAccessLabel => UiStrings.Get("Menu_Access");

    /// <summary>Gets the label of the Activity and history row.</summary>
    public string MenuActivityLabel => UiStrings.Get("Menu_Activity");

    /// <summary>Gets the label of the Settings row and of the gear.</summary>
    public string MenuSettingsLabel => UiStrings.Get("Menu_Settings");

    /// <summary>Gets the header of the About footer.</summary>
    public string MenuAboutTitle => UiStrings.Get("Menu_About");

    /// <summary>Gets the version line of the About footer: informational version.</summary>
    public string MenuAboutLine => UiStrings.Format("Menu_AboutLine", InformationalVersion());

    /// <summary>Gets the command opening the expanded window on History (Activity and history row).</summary>
    public ICommand OpenActivityCommand =>
        _openActivityCommand ??= new ViewModels.RelayCommand(() => OpenExpandedPage(ExpandedPage.History));

    /// <summary>Gets the command opening the expanded window on Settings (gear and Settings row).</summary>
    public ICommand OpenSettingsCommand =>
        _openSettingsCommand ??= new ViewModels.RelayCommand(() => OpenExpandedPage(ExpandedPage.Settings));

    /// <summary>Opens the expanded window on a page.</summary>
    /// <param name="page">Page to show.</param>
    public void OpenExpandedPage(ExpandedPage page) => OpenPage(page);

    /// <summary>Opens the expanded window on History, selecting the entry of a call.</summary>
    /// <param name="callId">Call identifier.</param>
    public void OpenCallDetails(string callId) => OpenCallInHistory(callId);

    /// <summary>Gets a snapshot of every pending approval, oldest first (the overlay stacks them).</summary>
    /// <returns>The pending approvals.</returns>
    public System.Collections.Generic.IReadOnlyList<PendingApproval> SnapshotPendingApprovals() =>
        _approvalStateMachine?.SnapshotPending() ?? Array.Empty<PendingApproval>();

    /// <summary>Raises the change notifications of the menu header.</summary>
    internal void NotifyMenuState()
    {
        OnPropertyChanged(nameof(MenuTitle));
        OnPropertyChanged(nameof(MenuStateLine));
        OnPropertyChanged(nameof(RailConnectionCaption));
    }

    private static StatePresentation DescribeItem(ActivityItem item)
    {
        StatePresentation presentation = StatePresentationMapper.Describe(item.UiState);
        return item.ErrorKind switch
        {
            // The AI sent a request it adjusts by itself: calm grey, never red.
            ErrorKind.AiAdjusted => presentation with { IconKey = "Icon.Circle", Tone = UiTone.Neutral, IsAssertive = false },

            // A rule or a choice of the user stopped the call: grey too.
            ErrorKind.Refused => presentation with { IconKey = "Icon.Cross", Tone = UiTone.Neutral, IsAssertive = false },
            ErrorKind.Informational => presentation with { IconKey = FeedbackRules.InfoIconKey, Tone = FeedbackRules.InfoTone, IsAssertive = false },
            _ => presentation,
        };
    }

    private static string ErrorText(string errorCode) =>
        ErrorPresentation.Classify(errorCode) == ErrorKind.AiAdjusted
            ? UiStrings.Get("State_AiAdjusted")
            : UiStrings.ErrorLabel(errorCode);

    private static string InformationalVersion()
    {
        string? informational = typeof(PanelViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational))
        {
            return typeof(PanelViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        // The build adds "+commit" to the informational version: the user sees only the version.
        return informational!.Split('+')[0];
    }
}
