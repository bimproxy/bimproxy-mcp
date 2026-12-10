// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Input;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>
/// Status page part of the view model: the protections in force (privacy, approval, expert mode) and the
/// commands that open the page where each one is changed.
/// </summary>
public sealed partial class PanelViewModel
{
    private ICommand? _openStatusCommand;
    private ICommand? _openHistoryCommand;
    private ICommand? _openExpertSettingsCommand;

    /// <summary>Gets the title of the group that shows the protections in force.</summary>
    public string StatusProtectionSection => UiStrings.Get("Status_ProtectionSection");

    /// <summary>Gets the icon shown next to the privacy level.</summary>
    public string StatusPrivacyIconKey => ProtectionSummary.PrivacyIconKey;

    /// <summary>Gets the privacy level in use now.</summary>
    public string StatusPrivacyValue => UiStrings.Get(Protection.PrivacyLabelKey);

    /// <summary>Gets the tone of the privacy level: a warning when nothing is masked.</summary>
    public UiTone StatusPrivacyTone => Protection.PrivacyTone;

    /// <summary>Gets the approval mode in force: on or off.</summary>
    public string StatusApprovalValue => UiStrings.Get(Protection.ApprovalValueKey);

    /// <summary>Gets a value indicating whether the expert mode row is shown (scripts are not off).</summary>
    public bool StatusExpertVisible => Protection.ShowExpert;

    /// <summary>Gets the script mode in force.</summary>
    public string StatusExpertValue => UiStrings.Get(Protection.ExpertValueKey);

    /// <summary>Gets the tone of the script mode: a warning as soon as scripts are on.</summary>
    public UiTone StatusExpertTone => Protection.ExpertTone;

    /// <summary>Gets the screen reader name of the Status item of the rail: it says how many things wait for the user.</summary>
    public string NavStatusAutomation => HasApprovalsBadge
        ? NavStatus + ", " + SectionNeedsYou + " (" + ApprovalsCount.ToString(System.Globalization.CultureInfo.CurrentCulture) + ")"
        : NavStatus;

    /// <summary>
    /// Gets the screen reader name of the privacy button of the menu: the level in use, and what the button opens.
    /// </summary>
    public string MenuPrivacyAutomation => UiStrings.Format("Menu_PrivacyAutomation", StatusPrivacyValue);

    /// <summary>Gets the command that opens the Status page of the window.</summary>
    public ICommand OpenStatusCommand =>
        _openStatusCommand ??= new RelayCommand(() => OpenExpandedPage(ExpandedPage.Status));

    /// <summary>Gets the command that opens the History page of the window.</summary>
    public ICommand OpenHistoryCommand =>
        _openHistoryCommand ??= new RelayCommand(() => OpenExpandedPage(ExpandedPage.History));

    /// <summary>Gets the command that opens the expert mode sub-page of the Settings page.</summary>
    public ICommand OpenExpertSettingsCommand =>
        _openExpertSettingsCommand ??= new RelayCommand(() =>
        {
            OpenExpandedPage(ExpandedPage.Settings);
            ShowSettingsSubPage(SettingsSubPage.Expert);
        });

    private ProtectionSummary Protection =>
        ProtectionSummary.From(PrivacyLevel, _approvalModeEnabled, CurrentExpert.Mode);

    private void NotifyProtection()
    {
        OnPropertyChanged(nameof(StatusApprovalValue));
        OnPropertyChanged(nameof(StatusExpertVisible));
        OnPropertyChanged(nameof(StatusExpertValue));
        OnPropertyChanged(nameof(StatusExpertTone));
    }
}
