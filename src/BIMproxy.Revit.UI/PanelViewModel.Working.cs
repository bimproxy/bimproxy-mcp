// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows.Input;
using System.Windows.Threading;
using BIMproxy.Core.Activity;
using BIMproxy.Revit.UI.Resources;

namespace BIMproxy.Revit.UI;

/// <summary>
/// "The AI is working" indicator without flicker: most calls last a few milliseconds, so the bar appears only when an
/// action is still running after <see cref="WorkingShowDelay"/> (or immediately once determinate progress arrives),
/// and once shown it stays at least <see cref="WorkingMinimumVisible"/>.
/// Also exposes the window Cancel command for active write operations.
/// </summary>
public sealed partial class PanelViewModel
{
    private static readonly TimeSpan WorkingShowDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan WorkingMinimumVisible = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan DisconnectGrace = TimeSpan.FromSeconds(3);

    private DispatcherTimer? _workingShowTimer;
    private DispatcherTimer? _workingHideTimer;
    private DispatcherTimer? _disconnectTimer;
    private DateTime _workingShownAt;
    private bool _isWorkingVisible;
    private ICallCanceller? _callCanceller;
    private ICommand? _cancelCurrentActionCommand;

    /// <summary>Gets a value indicating whether the "working" bar and card are shown.</summary>
    public bool IsWorkingVisible
    {
        get => _isWorkingVisible;
        private set
        {
            if (_isWorkingVisible != value)
            {
                _isWorkingVisible = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AccessSubtitle));
                OnPropertyChanged(nameof(WorkingProgress));
            }
        }
    }

    /// <summary>Gets the progress of the current action, 0..1, or -1 when unknown.</summary>
    public double WorkingProgress => CurrentHasProgress && CurrentProgressTotal > 0
        ? CurrentProgressCurrent / CurrentProgressTotal
        : -1;

    /// <summary>Gets the localized label of the Cancel button for active write calls.</summary>
    public string CancelActionLabel => UiStrings.Get("Action_Cancel");

    /// <summary>Gets the accessible name of the Cancel button for active write calls.</summary>
    public string CancelActionAutomation => UiStrings.Get("Action_CancelAutomation");

    /// <summary>Gets a value indicating whether the currently running action is a cancellable write call.</summary>
    public bool CanCancelCurrentAction =>
        _callCanceller is not null
        && _recent.CurrentAction is { } current
        && _callCanceller.CanCancel(current.CallId);

    /// <summary>Gets the command that cancels the currently running write call.</summary>
    public ICommand CancelCurrentActionCommand =>
        _cancelCurrentActionCommand ??= new ViewModels.RelayCommand(CancelCurrentAction, () => CanCancelCurrentAction);

    /// <summary>Attaches the active-call canceller so the window Cancel button can stop running writes.</summary>
    /// <param name="canceller">Active-call canceller.</param>
    public void AttachCanceller(ICallCanceller canceller)
    {
        _callCanceller = canceller ?? throw new ArgumentNullException(nameof(canceller));
        NotifyCancelState();
    }

    private void CancelCurrentAction()
    {
        if (_callCanceller is null || _recent.CurrentAction is not { } current)
        {
            return;
        }

        _ = _callCanceller.TryCancel(current.CallId);
        NotifyCancelState();
    }

    private void NotifyCancelState()
    {
        OnPropertyChanged(nameof(CanCancelCurrentAction));
        (_cancelCurrentActionCommand as ViewModels.RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void UpdateWorkingIndicator()
    {
        _workingShowTimer ??= CreateTimer(WorkingShowDelay, () =>
        {
            if (HasCurrentAction)
            {
                _workingShownAt = DateTime.UtcNow;
                IsWorkingVisible = true;
            }
        });
        _workingHideTimer ??= CreateTimer(WorkingMinimumVisible, () => IsWorkingVisible = HasCurrentAction);

        if (HasCurrentAction)
        {
            _workingHideTimer.Stop();
            if (CurrentHasProgress && !IsWorkingVisible)
            {
                _workingShowTimer.Stop();
                _workingShownAt = DateTime.UtcNow;
                IsWorkingVisible = true;
            }
            else if (!IsWorkingVisible && !_workingShowTimer.IsEnabled)
            {
                _workingShowTimer.Start();
            }

            OnPropertyChanged(nameof(WorkingProgress));
            NotifyCancelState();
            if (IsWorkingVisible)
            {
                OnPropertyChanged(nameof(AccessSubtitle));
            }

            return;
        }

        _workingShowTimer.Stop();
        NotifyCancelState();
        if (!IsWorkingVisible)
        {
            return;
        }

        TimeSpan remaining = WorkingMinimumVisible - (DateTime.UtcNow - _workingShownAt);
        if (remaining <= TimeSpan.Zero)
        {
            IsWorkingVisible = false;
            return;
        }

        _workingHideTimer.Interval = remaining;
        _workingHideTimer.Start();
    }

    private DispatcherTimer CreateTimer(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = interval };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            UiDispatch.RunGuarded(tick);
        };
        return timer;
    }

    private void StopWorkingTimers()
    {
        _workingShowTimer?.Stop();
        _workingHideTimer?.Stop();
        _disconnectTimer?.Stop();
    }
}
