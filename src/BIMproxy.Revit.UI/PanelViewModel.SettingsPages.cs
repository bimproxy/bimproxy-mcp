// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Input;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>
/// Settings page layout part of the view model: the two sub-pages (pause of an AI that loops, expert mode), the values
/// shown on the rows that open them, and the texts of the grouped rows.
/// </summary>
public sealed partial class PanelViewModel
{
    private readonly SettingsNavigation _settingsNavigation = new();
    private ICommand? _openSafetyLimitsCommand;
    private ICommand? _openExpertCommand;
    private ICommand? _settingsBackCommand;

    /// <summary>Gets what the Settings page shows: its main list or a sub-page.</summary>
    public SettingsSubPage SettingsSubPage => _settingsNavigation.Current;

    /// <summary>Gets a value indicating whether the main list of settings is shown.</summary>
    public bool IsSettingsMain => _settingsNavigation.Current == SettingsSubPage.Main;

    /// <summary>Gets a value indicating whether the safety limits sub-page is shown.</summary>
    public bool IsSettingsSafetyLimits => _settingsNavigation.Current == SettingsSubPage.SafetyLimits;

    /// <summary>Gets a value indicating whether the expert mode sub-page is shown.</summary>
    public bool IsSettingsExpert => _settingsNavigation.Current == SettingsSubPage.Expert;

    /// <summary>Gets the command that opens the safety limits sub-page.</summary>
    public ICommand OpenSafetyLimitsCommand =>
        _openSafetyLimitsCommand ??= new RelayCommand(() => ShowSettingsSubPage(SettingsSubPage.SafetyLimits));

    /// <summary>Gets the command that opens the expert mode sub-page.</summary>
    public ICommand OpenExpertCommand =>
        _openExpertCommand ??= new RelayCommand(() => ShowSettingsSubPage(SettingsSubPage.Expert));

    /// <summary>Gets the command that goes back from a sub-page to the main list of settings.</summary>
    public ICommand SettingsBackCommand =>
        _settingsBackCommand ??= new RelayCommand(() => ShowSettingsSubPage(SettingsSubPage.Main));

    /// <summary>Gets a value indicating whether a confirmation card is open on the Settings page.</summary>
    public bool IsSettingsConfirmationOpen => ExpertWarningVisible || ExpertPermissionWarningVisible || PrivacyOpenConfirmationVisible;

    /// <summary>Gets the title of the group that holds the display switches.</summary>
    public string SettingsDisplaySection => UiStrings.Get("Settings_DisplaySection");

    /// <summary>Gets the label of the row and the title of the sub-page of the pause of an AI that loops.</summary>
    public string SettingsSafetyLimitsTitle => UiStrings.Get("Settings_SafetyLimitsTitle");

    /// <summary>Gets the second line of the row that opens the pause of an AI that loops.</summary>
    public string SettingsSafetyLimitsDescription => UiStrings.Get("Settings_SafetyLimitsDescription");

    /// <summary>Gets a value indicating whether the deletion number is shown: it has no effect when every deletion waits for a click.</summary>
    public bool IsDeleteLimitUsed => _approvalDestructiveScope == ApprovalDestructiveScope.NeedsHuman;

    /// <summary>Gets the label of the row that says from how many deletions a card appears.</summary>
    public string SettingsDeleteRowLabel => UiStrings.Get("Settings_DeleteRowLabel");

    /// <summary>Gets the label of the row that says from how many changes a card appears.</summary>
    public string SettingsModifyRowLabel => UiStrings.Get("Settings_ModifyRowLabel");

    /// <summary>Gets the words before a number: "more than".</summary>
    public string SettingsMoreThan => UiStrings.Get("Settings_MoreThan");

    /// <summary>Gets the explanation under the limits of the safety stop.</summary>
    public string SettingsCircuitBreakerFooter => UiStrings.Get("Settings_CircuitBreakerFooter");

    /// <summary>Gets the screen reader name of the back row of a sub-page.</summary>
    public string SettingsBackAutomation => UiStrings.Get("Settings_BackAutomation");

    /// <summary>Gets the short visible label of the write switch of a folder.</summary>
    public string SettingsFolderWriteShort => UiStrings.Get("Settings_FolderWriteShort");

    /// <summary>Gets the script mode in force, shown on the row that opens the expert mode.</summary>
    public string SettingsExpertRowValue =>
        IsExpertTrust ? SettingsExpertModeTrust : IsExpertAsk ? SettingsExpertModeAsk : SettingsExpertModeOff;

    /// <summary>Gets the tone of the value of the expert mode row: a warning as soon as scripts are on.</summary>
    public UiTone SettingsExpertRowTone => IsExpertOn ? UiTone.Warn : UiTone.Neutral;

    /// <summary>
    /// Gets a value indicating whether the update notice is managed by the organization and cannot be changed here.
    /// </summary>
    public bool IsUpdateNoticeLocked => _updates?.ManagedOff == true;

    /// <summary>
    /// Gets the second line of the update notice row: the reason when the setting is locked, nothing otherwise.
    /// </summary>
    public string SettingsUpdatesLockedLine => IsUpdateNoticeLocked ? UiStrings.Get("Settings_UpdatesManaged") : string.Empty;

    /// <summary>Gets the second line of the update notice row: the reason when it is locked, else what is sent, to whom, and that nothing is installed.</summary>
    public string SettingsUpdatesRowDescription => IsUpdateNoticeLocked ? UiStrings.Get("Settings_UpdatesManaged") : UiStrings.Get("Settings_UpdatesDescription");

    /// <summary>Gets the title of the group that holds the expert mode row.</summary>
    public string SettingsExpertGroupTitle => UiStrings.Get("Settings_ExpertGroupTitle");

    /// <summary>Gets the second line of the expert mode row.</summary>
    public string SettingsExpertRowDescription => UiStrings.Get("Settings_ExpertRowDescription");

    private void ShowSettingsSubPage(SettingsSubPage page)
    {
        if (_settingsNavigation.Open(page))
        {
            NotifySettingsNavigation();
        }
    }

    private void LeaveSettingsPage()
    {
        if (_settingsNavigation.LeavePage())
        {
            NotifySettingsNavigation();
        }
    }

    private void NotifySettingsNavigation()
    {
        OnPropertyChanged(nameof(SettingsSubPage));
        OnPropertyChanged(nameof(IsSettingsMain));
        OnPropertyChanged(nameof(IsSettingsSafetyLimits));
        OnPropertyChanged(nameof(IsSettingsExpert));
    }

    private void NotifySettingsSummaries()
    {
        OnPropertyChanged(nameof(SettingsExpertRowValue));
        OnPropertyChanged(nameof(SettingsExpertRowTone));
        OnPropertyChanged(nameof(IsSettingsConfirmationOpen));
        NotifyProtection();
    }
}
