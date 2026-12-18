// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using BIMproxy.Contracts;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Cuts the test process (and every server process it starts, which inherits its environment) from the real BIMproxy of
/// the PC: a Revit running the add-in, a Claude Desktop server or a user <c>settings.json</c> must never be discovered or
/// read by a test. Individual tests still pass their own folders explicitly; this is the safety net for the ones that do not.
/// </summary>
internal static class TestEnvironmentIsolation
{
    /// <summary>Environment variables of the server that select an instance, tune it or move one of its folders; removed so a developer's shell cannot leak in.</summary>
    private static readonly string[] ClearedVariables =
    [
        "BIMPROXY_REVIT_PID", "BIMPROXY_APPROVAL_TIMEOUT_MS", "BIMPROXY_LOG_LEVEL",
        "BIMPROXY_SESSIONS_DIR", "BIMPROXY_LOG_DIR", "BIMPROXY_SETTINGS_PATH",
    ];

    /// <summary>Gets the data folder of this test run (sessions, logs, settings and everything else BIMproxy keeps).</summary>
    internal static string Root { get; } = Path.Combine(Path.GetTempPath(), "bimproxy-server-tests-env-" + Guid.NewGuid().ToString("N"));

#pragma warning disable CA2255 // A test assembly has no entry point under its control: the module initializer runs before any test and before any server process starts.
    [ModuleInitializer]
    internal static void Apply()
#pragma warning restore CA2255
    {
        // Every test class waits on pipes and child processes at once: on a 2-core CI runner the default minimum of 2 worker
        // threads makes the pool add one thread every 500 ms, which starves handshakes that have a few seconds to complete.
        ThreadPool.SetMinThreads(Math.Max(Environment.ProcessorCount * 8, 32), Math.Max(Environment.ProcessorCount * 8, 32));
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, Root);
        foreach (string name in ClearedVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }
}
