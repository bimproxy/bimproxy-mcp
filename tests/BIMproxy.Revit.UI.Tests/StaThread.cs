// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace BIMproxy.Revit.UI.Tests;

/// <summary>
/// One long-lived STA thread that owns the WPF <see cref="Application"/> and its dispatcher: WPF allows a single
/// application per process and every element must be created and used on the thread that owns it.
/// </summary>
internal static class StaThread
{
    private static readonly BlockingCollection<Action> Work = new();
    private static readonly Lazy<Thread> Worker = new(Start);

    /// <summary>Runs <paramref name="action"/> on the STA thread and returns when it has finished (exceptions are rethrown).</summary>
    public static void Run(Action action)
    {
        _ = Worker.Value;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Work.Add(() =>
        {
            try
            {
                action();
                done.SetResult(true);
            }
#pragma warning disable CA1031 // The exception is handed back to the calling test thread, not swallowed.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        });
        done.Task.GetAwaiter().GetResult();
    }

    private static Thread Start()
    {
        var thread = new Thread(() =>
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            _ = Dispatcher.CurrentDispatcher;
            foreach (Action item in Work.GetConsumingEnumerable())
            {
                item();
            }
        })
        {
            IsBackground = true,
            Name = "BIMproxy UI tests (STA)",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }
}
