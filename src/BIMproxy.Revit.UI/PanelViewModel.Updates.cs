// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BIMproxy.Core.Updates;
using BIMproxy.Revit.UI.Resources;

namespace BIMproxy.Revit.UI;

/// <summary>The update notice (ADR 0029): the user's switch and status in Settings, the notice in the menu, a line in the ribbon tooltip.</summary>
public sealed partial class PanelViewModel
{
    private UpdateNoticeStore? _updates;
    private IUpdateChecker? _updateChecker;
    private bool _isCheckingUpdates;
    private bool _lastCheckFailed;
    private ICommand? _checkUpdatesCommand;
    private ICommand? _openReleaseCommand;
    private ICommand? _dismissUpdateCommand;

    /// <summary>Gets the Settings Updates section header.</summary>
    public string SettingsUpdatesSection => UiStrings.Get("Settings_UpdatesSection");

    /// <summary>Gets the update notice switch label.</summary>
    public string SettingsUpdatesLabel => UiStrings.Get("Settings_UpdatesLabel");

    /// <summary>Gets the update notice switch description (what is sent, and that nothing is installed).</summary>
    public string SettingsUpdatesDescription => _updates?.ManagedOff == true
        ? UiStrings.Get("Settings_UpdatesManaged")
        : UiStrings.Get("Settings_UpdatesDescription");

    /// <summary>Gets a value indicating whether the user may change the switch (not when an administrator turned it off).</summary>
    public bool CanChangeUpdateNotice => _updates is not null && !_updates.ManagedOff;

    /// <summary>Gets or sets whether the user wants to be told about new versions.</summary>
    public bool UpdateNoticeEnabled
    {
        get => _updates?.IsOn == true;
        set
        {
            if (_updates is null || _updates.ManagedOff || _updates.IsOn == value)
            {
                return;
            }

            _lastCheckFailed = false;
            _ = _updates.SetNotify(value);

            // Turned on: check at once, so the user sees the answer while the setting is in front of them.
            if (value)
            {
                CheckUpdatesNow();
            }
        }
    }

    /// <summary>Gets the status line of the Updates section.</summary>
    public string UpdateStatusText
    {
        get
        {
            if (_updates is null || !_updates.IsOn)
            {
                return UiStrings.Format("Update_Installed", InformationalVersion());
            }

            if (_updates.Available is { } available)
            {
                return UiStrings.Format("Update_StatusAvailable", available.ToString());
            }

            if (_isCheckingUpdates)
            {
                return UiStrings.Get("Update_StatusChecking");
            }

            if (_lastCheckFailed)
            {
                return UiStrings.Get("Update_StatusUnavailable");
            }

            return _updates.Current.LastCheckUtc is { } last
                ? UiStrings.Format("Update_StatusUpToDate", last.ToLocalTime().ToString("d", CultureInfo.CurrentCulture))
                : UiStrings.Get("Update_StatusNotChecked");
        }
    }

    /// <summary>Gets the label of the action next to the status (download when a version is available, else check now).</summary>
    public string UpdateActionLabel => _updates?.Available is not null ? UiStrings.Get("Update_Download") : UiStrings.Get("Update_CheckNow");

    /// <summary>Gets a value indicating whether the status row shows its action.</summary>
    public bool HasUpdateAction => _updates?.IsOn == true && !_isCheckingUpdates;

    /// <summary>Gets the command of the status row action.</summary>
    public ICommand UpdateActionCommand => _updates?.Available is not null ? OpenReleaseCommand : CheckUpdatesCommand;

    /// <summary>Gets the command checking for a new version now.</summary>
    public ICommand CheckUpdatesCommand => _checkUpdatesCommand ??= new ViewModels.RelayCommand(CheckUpdatesNow);

    /// <summary>Gets the command opening the release page of the available version in the browser.</summary>
    public ICommand OpenReleaseCommand => _openReleaseCommand ??= new ViewModels.RelayCommand(OpenReleasePage);

    /// <summary>Gets the command closing the menu notice for this version ("Later").</summary>
    public ICommand DismissUpdateCommand => _dismissUpdateCommand ??= new ViewModels.RelayCommand(() => _ = _updates?.DismissAvailable());

    /// <summary>Gets a value indicating whether the menu shows the new version notice.</summary>
    public bool HasUpdateNotice => _updates?.ShowsNotice == true;

    /// <summary>Gets the title of the menu notice.</summary>
    public string MenuUpdateTitle => _updates?.Available is { } v ? UiStrings.Format("Menu_UpdateTitle", v.ToString()) : string.Empty;

    /// <summary>Gets the action line of the menu notice.</summary>
    public string MenuUpdateLine => UiStrings.Get("Menu_UpdateLine");

    /// <summary>Gets the label of the "Later" button of the menu notice.</summary>
    public string MenuUpdateLater => UiStrings.Get("Menu_UpdateLater");

    /// <summary>Gets the ribbon tooltip line about a new version, or an empty text.</summary>
    private string RibbonUpdateLine => _updates?.Available is { } v ? Environment.NewLine + UiStrings.Format("Update_RibbonLine", v.ToString()) : string.Empty;

    /// <summary>Connects the update notice. Called once by the add-in at start.</summary>
    /// <param name="store">The update notice state.</param>
    /// <param name="checker">The update check.</param>
    public void AttachUpdates(UpdateNoticeStore store, IUpdateChecker checker)
    {
        if (_updates is not null)
        {
            _updates.Changed -= OnUpdatesChanged;
        }

        _updates = store ?? throw new ArgumentNullException(nameof(store));
        _updateChecker = checker ?? throw new ArgumentNullException(nameof(checker));
        _updates.Changed += OnUpdatesChanged;
        NotifyUpdates();
    }

    private void OnUpdatesChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (!_disposed)
            {
                NotifyUpdates();
            }
        });

    private void CheckUpdatesNow()
    {
        if (_updateChecker is null || _isCheckingUpdates)
        {
            return;
        }

        _isCheckingUpdates = true;
        NotifyUpdates();
        IUpdateChecker checker = _updateChecker;

        // Off the UI thread: Revit never waits for the network.
        _ = Task.Run(() => checker.CheckNowAsync(CancellationToken.None)).ContinueWith(
            task => _dispatcher.BeginInvokeSafe(() =>
            {
                _isCheckingUpdates = false;
                _lastCheckFailed = task.Status != TaskStatus.RanToCompletion || task.Result == UpdateCheckOutcome.Unavailable;
                if (!_disposed)
                {
                    NotifyUpdates();
                }
            }),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    // The address is a constant prefix plus a validated version (UpdateEndpoint.ReleasePage): never a text from the network.
    private void OpenReleasePage()
    {
        if (_updates?.Available is not { } available)
        {
            return;
        }

        try
        {
            _ = Process.Start(new ProcessStartInfo(UpdateEndpoint.ReleasePage(available)) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // No default browser configured: nothing to open.
        }
    }

    private void NotifyUpdates()
    {
        OnPropertyChanged(nameof(UpdateNoticeEnabled));
        OnPropertyChanged(nameof(CanChangeUpdateNotice));
        OnPropertyChanged(nameof(SettingsUpdatesDescription));
        OnPropertyChanged(nameof(UpdateStatusText));
        OnPropertyChanged(nameof(UpdateActionLabel));
        OnPropertyChanged(nameof(UpdateActionCommand));
        OnPropertyChanged(nameof(HasUpdateAction));
        OnPropertyChanged(nameof(HasUpdateNotice));
        OnPropertyChanged(nameof(MenuUpdateTitle));
        NotifyHeadlineAndRibbon();
    }
}
