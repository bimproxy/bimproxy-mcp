// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BIMproxy.Core.Execution;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

public sealed partial class PanelViewModel
{
    private CircuitBreakerMonitor? _circuitMonitor;
    private ICircuitBreakerRearmer? _circuitRearmer;
    private ICommand? _rearmCircuitCommand;
    private bool _isRearmingCircuit;
    private bool _lastReportedCircuitOpen;

    /// <summary>Gets a value indicating whether the anti-loop circuit breaker is currently open.</summary>
    public bool IsCircuitOpen => _circuitMonitor?.IsOpen == true;

    /// <summary>Gets the active circuit breaker trip when open, else null.</summary>
    public CircuitBreakerTrip? ActiveCircuitTrip => _circuitMonitor?.ActiveTrip;

    /// <summary>Gets the localized title for the circuit breaker alert card.</summary>
    public string CircuitOpenTitle => UiStrings.Get("CircuitBreaker_OpenTitle");

    /// <summary>Gets the localized summary explaining why the circuit breaker tripped and the remaining cooldown.</summary>
    public string CircuitOpenSummary
    {
        get
        {
            CircuitBreakerTrip? trip = _circuitMonitor?.ActiveTrip;
            if (trip is null)
            {
                return string.Empty;
            }

            string reasonText = trip.Reason switch
            {
                CircuitBreakerTripReason.RepeatedIdenticalCalls => UiStrings.Format(
                    "CircuitBreaker_ReasonIdentical",
                    trip.ObservedCount,
                    trip.Tool),
                CircuitBreakerTripReason.ConsecutiveFailures => UiStrings.Format(
                    "CircuitBreaker_ReasonFailures",
                    trip.ObservedCount,
                    trip.Tool),
                CircuitBreakerTripReason.RateLimitExceeded => UiStrings.Format(
                    "CircuitBreaker_ReasonRate",
                    trip.ObservedCount,
                    trip.Threshold),
                _ => UiStrings.Get("CircuitBreaker_OpenTitle"),
            };

            TimeSpan remaining = _circuitMonitor!.RemainingCooldown;
            int seconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
            string countdown = UiStrings.Format("CircuitBreaker_ResumesIn", seconds);
            return string.Format(CultureInfo.CurrentCulture, "{0} · {1}", reasonText, countdown);
        }
    }

    /// <summary>Gets the localized label for the one-click "Re-arm" button.</summary>
    public string CircuitRearmLabel => UiStrings.Get("CircuitBreaker_RearmButton");

    /// <summary>Gets the command invoked by the "Re-arm" button.</summary>
    public ICommand RearmCircuitCommand =>
        _rearmCircuitCommand ??= new RelayCommand(() => _ = RearmCircuitAsync(CancellationToken.None), () => IsCircuitOpen && !_isRearmingCircuit);

    /// <summary>Attaches the circuit breaker state monitor and re-arm bridge.</summary>
    /// <param name="monitor">Mirrored circuit breaker state.</param>
    /// <param name="rearmer">IPC re-arm bridge to connected MCP servers.</param>
    public void AttachCircuitBreaker(CircuitBreakerMonitor monitor, ICircuitBreakerRearmer rearmer)
    {
        if (_circuitMonitor is not null)
        {
            _circuitMonitor.StateChanged -= OnCircuitBreakerStateChanged;
        }

        _circuitMonitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _circuitRearmer = rearmer ?? throw new ArgumentNullException(nameof(rearmer));
        _circuitMonitor.StateChanged += OnCircuitBreakerStateChanged;
        _lastReportedCircuitOpen = _circuitMonitor.IsOpen;
        NotifyCircuitBreakerState();
    }

    /// <summary>Re-arms the circuit breaker in connected MCP servers and closes the alert in the window.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the circuit was re-armed.</returns>
    public async Task<bool> RearmCircuitAsync(CancellationToken cancellationToken)
    {
        if (_disposed || _isRearmingCircuit || _circuitRearmer is null)
        {
            return false;
        }

        _isRearmingCircuit = true;
        await _dispatcher.InvokeAsyncSafe(() => (_rearmCircuitCommand as RelayCommand)?.RaiseCanExecuteChanged()).ConfigureAwait(true);

        bool rearmed;
        try
        {
            rearmed = await _circuitRearmer.RearmAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // UI boundary: never crash WPF if IPC re-arm encounters an unexpected error.
        catch (Exception)
#pragma warning restore CA1031
        {
            rearmed = false;
        }

        await _dispatcher.InvokeAsyncSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            _isRearmingCircuit = false;
            _lastReportedCircuitOpen = IsCircuitOpen;
            NotifyCircuitBreakerState();
            if (rearmed)
            {
                ShowToast(UiStrings.Get("CircuitBreaker_RearmedToast"));
            }
        }).ConfigureAwait(true);

        return rearmed;
    }

    private void RefreshCircuitBreakerCountdown()
    {
        if (_circuitMonitor is null)
        {
            return;
        }

        bool isOpen = _circuitMonitor.IsOpen;
        if (isOpen || _lastReportedCircuitOpen)
        {
            _lastReportedCircuitOpen = isOpen;
            NotifyCircuitBreakerState();
        }
    }

    private void DisposeCircuitBreaker()
    {
        if (_circuitMonitor is not null)
        {
            _circuitMonitor.StateChanged -= OnCircuitBreakerStateChanged;
        }
    }

    private void OnCircuitBreakerStateChanged(object? sender, CircuitBreakerTrip? trip) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            _lastReportedCircuitOpen = _circuitMonitor?.IsOpen == true;
            NotifyCircuitBreakerState();
        });

    private void NotifyCircuitBreakerState()
    {
        OnPropertyChanged(nameof(IsCircuitOpen));
        OnPropertyChanged(nameof(ActiveCircuitTrip));
        OnPropertyChanged(nameof(CircuitOpenSummary));
        (_rearmCircuitCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }
}
