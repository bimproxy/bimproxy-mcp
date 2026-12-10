// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Threading;

namespace BIMproxy.Core.Execution;

/// <summary>Process-wide flag raised as soon as Revit starts closing (ApplicationClosing or OnShutdown).</summary>
public static class ShutdownState
{
    private static int _shuttingDown;

    /// <summary>Whether the shutdown has begun.</summary>
    public static bool IsShuttingDown => Volatile.Read(ref _shuttingDown) != 0;

    /// <summary>Raises the flag. Idempotent.</summary>
    public static bool Begin() => Interlocked.Exchange(ref _shuttingDown, 1) == 0;

    /// <summary>Clears the flag (tests only: a Revit process never restarts its add-ins).</summary>
    internal static void ResetForTests() => Volatile.Write(ref _shuttingDown, 0);
}
