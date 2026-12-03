// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;
using BIMproxy.Core;
using BIMproxy.Core.Execution;

namespace BIMproxy.Revit.Execution;

/// <summary>
/// The only way to touch the Revit API from BIMproxy: work items run one at a time on Revit's main thread
/// through a single <see cref="ExternalEvent"/>. See docs/adr/0005-revit-execution-queue.md.
/// </summary>
public interface IRevitExecutor
{
    /// <summary>
    /// Runs <paramref name="work"/> on Revit's main thread.
    /// Fails with <c>revit_dialog_open</c>, <c>document_synchronizing</c>, or <c>revit_busy</c> if Revit does not pick
    /// it up within the queue wait timeout, and with <c>cancelled</c> if cancelled before it starts.
    /// Once started, the work observes the cancellation token cooperatively.
    /// </summary>
    /// <typeparam name="T">Result type.</typeparam>
    /// <param name="work">The work. It must be short, never block, never wait on another thread.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="onWaiting">Optional callback invoked with a technical cause when the item waits in the queue for more than 1 s.</param>
    /// <returns>The result.</returns>
    Task<T> InvokeAsync<T>(
        Func<UIApplication, CancellationToken, T> work,
        CancellationToken cancellationToken,
        Action<string>? onWaiting = null);
}

/// <summary>Default <see cref="IRevitExecutor"/>. Must be created in a Revit API context (OnStartup).</summary>
internal sealed class RevitExecutor : IRevitExecutor, IExternalEventHandler, IDisposable
{
    /// <summary>Maximum time spent in one ExternalEvent callback before yielding to Revit.</summary>
    private static readonly TimeSpan SliceBudget = TimeSpan.FromMilliseconds(250);

    /// <summary>Delay before publishing a WaitingForRevit notification for a queued item.</summary>
    private static readonly TimeSpan WaitingNotificationDelay = TimeSpan.FromSeconds(1);

    /// <summary>Extra attempts to schedule the ExternalEvent when Revit does not accept it at once.</summary>
    private const int RaiseRetries = 10;

    /// <summary>Delay between two scheduling attempts (10 attempts: about 1 s in all).</summary>
    private static readonly TimeSpan RaiseRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentQueue<IWorkItem> _queue = new();
    private readonly BimproxyLimits _limits;
    private readonly RevitStateMonitor _monitor;
    private readonly ExternalEvent _event;
    private int _disposed;

    public RevitExecutor(BimproxyLimits limits, RevitStateMonitor monitor)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _event = ExternalEvent.Create(this);
    }

    public async Task<T> InvokeAsync<T>(
        Func<UIApplication, CancellationToken, T> work,
        CancellationToken cancellationToken,
        Action<string>? onWaiting = null)
    {
        if (work is null)
        {
            throw new ArgumentNullException(nameof(work));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var item = new WorkItem<T>(work, cancellationToken);
        _queue.Enqueue(item);
        // Revit occasionally answers Denied or TimedOut for a moment (seen in the integration runs right after a
        // failed write): retry briefly before reporting revit_busy. The item stays queued meanwhile, so any slice
        // that runs in between also picks it up.
        ExternalEventRequest request = _event.Raise();
        for (int attempt = 1; attempt <= RaiseRetries && !IsScheduled(request) && item.IsPending; attempt++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                item.TryAbandon(new OperationCanceledException());
                break;
            }

            await Task.Delay(RaiseRetryDelay).ConfigureAwait(false);
            request = _event.Raise();
        }

        if (!IsScheduled(request) && item.IsPending)
        {
            item.TryAbandon(RevitStatePolicy.CreateQueueTimeoutError(
                _monitor.Snapshot(),
                string.Format(CultureInfo.InvariantCulture, "Revit refused to schedule the call ({0}).", request)));
        }

        using CancellationTokenSource waitTimeout = new(_limits.QueueWaitTimeout);
        using CancellationTokenSource? waitingNotify = onWaiting is null ? null : new(WaitingNotificationDelay);
        CancellationTokenRegistration waitingRegistration = waitingNotify is not null && onWaiting is not null
            ? waitingNotify.Token.Register(
                static state =>
                {
                    (IWorkItem workItem, RevitStateMonitor monitor, Action<string> notify) = ((IWorkItem, RevitStateMonitor, Action<string>))state!;
                    if (workItem.IsPending)
                    {
                        notify(RevitStatePolicy.DescribeWaitingCause(monitor.Snapshot()));
                    }
                },
                ((IWorkItem)item, _monitor, onWaiting))
            : default;
        using (waitingRegistration)
        using (waitTimeout.Token.Register(
            static state =>
            {
                (IWorkItem workItem, RevitStateMonitor monitor) = ((IWorkItem, RevitStateMonitor))state!;
                workItem.TryAbandon(RevitStatePolicy.CreateQueueTimeoutError(monitor.Snapshot()));
            },
            ((IWorkItem)item, _monitor)))
        using (cancellationToken.Register(static state => ((IWorkItem)state!).TryAbandon(new OperationCanceledException()), item))
        {
            return await item.Task.ConfigureAwait(false);
        }
    }

    private static bool IsScheduled(ExternalEventRequest request) =>
        request is ExternalEventRequest.Accepted or ExternalEventRequest.Pending;

    public void Execute(UIApplication app)
    {
        _monitor.OnRevitAvailable();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < SliceBudget && _queue.TryDequeue(out IWorkItem? item))
        {
            item.Run(app);
        }

        if (!_queue.IsEmpty)
        {
            // Yield to Revit between slices so the UI stays responsive, then continue.
            if (!IsScheduled(_event.Raise()))
            {
                // Revit refused for the moment: items are still queued, so try again shortly instead of leaving them until another call arrives.
                ScheduleReraise(attempt: 1);
            }
        }
    }

    public string GetName() => "BIMproxy execution queue";

    private void ScheduleReraise(int attempt)
    {
        if (attempt > RaiseRetries || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = Task.Delay(RaiseRetryDelay).ContinueWith(
            _ =>
            {
                if (Volatile.Read(ref _disposed) == 0 && !_queue.IsEmpty && !IsScheduled(_event.Raise()))
                {
                    ScheduleReraise(attempt + 1);
                }
            },
            TaskScheduler.Default);
    }

    public void Dispose()
    {
        _ = Interlocked.Exchange(ref _disposed, 1);
        _event.Dispose();
    }

    private interface IWorkItem
    {
        bool IsPending { get; }

        void Run(UIApplication app);

        void TryAbandon(Exception reason);
    }

    private sealed class WorkItem<T> : IWorkItem
    {
        private const int Pending = 0;
        private const int Running = 1;
        private const int Abandoned = 2;

        private readonly Func<UIApplication, CancellationToken, T> _work;
        private readonly CancellationToken _cancellationToken;
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state;

        public WorkItem(Func<UIApplication, CancellationToken, T> work, CancellationToken cancellationToken)
        {
            _work = work;
            _cancellationToken = cancellationToken;
        }

        public bool IsPending => Volatile.Read(ref _state) == Pending;

        public Task<T> Task => _completion.Task;

        public void Run(UIApplication app)
        {
            if (Interlocked.CompareExchange(ref _state, Running, Pending) != Pending)
            {
                return;
            }

            try
            {
                _completion.TrySetResult(_work(app, _cancellationToken));
            }
#pragma warning disable CA1031 // Not swallowed: the exception is transferred to the awaiting caller, which maps it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _completion.TrySetException(ex);
            }
        }

        public void TryAbandon(Exception reason)
        {
            if (Interlocked.CompareExchange(ref _state, Abandoned, Pending) == Pending)
            {
                if (reason is OperationCanceledException)
                {
                    _completion.TrySetCanceled(_cancellationToken);
                }
                else
                {
                    _completion.TrySetException(reason);
                }
            }
        }
    }
}
