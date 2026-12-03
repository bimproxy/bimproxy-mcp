// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading.Tasks;
using System.Windows.Threading;
using BIMproxy.Core.Execution;

namespace BIMproxy.Revit.UI;

/// <summary>
/// The only way IPC, host and timer events reach WPF. Every helper does nothing once Revit is shutting down or the
/// dispatcher is stopping, and never lets an exception escape into the Revit message loop (it is reported to
/// <see cref="Faulted"/>).
/// </summary>
public static class UiDispatch
{
    /// <summary>Raised (warning level) with the exception of a UI action that failed or could not be queued.</summary>
    public static event Action<Exception>? Faulted;

    /// <summary>Gets a value indicating whether the dispatcher can still run UI work.</summary>
    /// <param name="dispatcher">The UI dispatcher.</param>
    /// <returns><see langword="true"/> when UI work may be queued.</returns>
    public static bool CanDispatch(Dispatcher dispatcher)
    {
        if (dispatcher is null)
        {
            throw new ArgumentNullException(nameof(dispatcher));
        }

        return !ShutdownState.IsShuttingDown && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished;
    }

    /// <summary>Queues <paramref name="action"/> on the UI thread unless the application is shutting down.</summary>
    /// <param name="dispatcher">The UI dispatcher.</param>
    /// <param name="action">The UI work.</param>
    public static void BeginInvokeSafe(this Dispatcher dispatcher, Action action)
    {
        if (action is null)
        {
            throw new ArgumentNullException(nameof(action));
        }

        if (!CanDispatch(dispatcher))
        {
            return;
        }

        try
        {
            _ = dispatcher.BeginInvoke(new Action(() => RunGuarded(action)));
        }
#pragma warning disable CA1031 // Never let a UI dispatch failure reach the Revit message loop.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Report(ex);
        }
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread unless the application is shutting down.</summary>
    /// <param name="dispatcher">The UI dispatcher.</param>
    /// <param name="action">The UI work.</param>
    /// <returns>A task completed when the work ran or was skipped; it never faults.</returns>
    public static Task InvokeAsyncSafe(this Dispatcher dispatcher, Action action)
    {
        if (action is null)
        {
            throw new ArgumentNullException(nameof(action));
        }

        if (!CanDispatch(dispatcher))
        {
            return Task.CompletedTask;
        }

        try
        {
            return dispatcher.InvokeAsync(new Action(() => RunGuarded(action))).Task;
        }
#pragma warning disable CA1031 // Never let a UI dispatch failure reach the Revit message loop.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Report(ex);
            return Task.CompletedTask;
        }
    }

    /// <summary>Runs UI work already on the UI thread (timer tick, event handler) with the same guarantees.</summary>
    /// <param name="action">The UI work.</param>
    public static void RunGuarded(Action action)
    {
        if (action is null)
        {
            throw new ArgumentNullException(nameof(action));
        }

        if (ShutdownState.IsShuttingDown)
        {
            return;
        }

        try
        {
            action();
        }
#pragma warning disable CA1031 // Never let a UI action failure reach the Revit message loop.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Report(ex);
        }
    }

    private static void Report(Exception ex)
    {
        try
        {
            Faulted?.Invoke(ex);
        }
#pragma warning disable CA1031 // The reporter itself must never throw into the message loop.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Reporting is best effort.
        }
    }
}
