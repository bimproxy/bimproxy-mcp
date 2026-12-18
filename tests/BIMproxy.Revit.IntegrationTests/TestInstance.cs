// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// The Revit instance a test run drives and the folder it writes to. Both come from the environment so that
/// <c>scripts/test-integration.ps1</c> can run one test process per Revit instance; unset, a run uses the first live
/// session and <c>%TEMP%</c>.
/// </summary>
internal static class TestInstance
{
    /// <summary>Process id of the Revit to drive. The MCP server started by the tests reads the same variable.</summary>
    public const string ProcessVariable = "BIMPROXY_REVIT_PID";

    /// <summary>Folder for the files the tests write (reports, exports, allowed folders).</summary>
    public const string OutputVariable = "BIMPROXY_TEST_OUTPUT";

    private static readonly Lazy<string> Output = new(() =>
    {
        string? folder = Environment.GetEnvironmentVariable(OutputVariable);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return Path.GetTempPath();
        }

        _ = Directory.CreateDirectory(folder);
        return Path.GetFullPath(folder);
    });

    public static string OutputFolder => Output.Value;

    /// <summary>The live session of the pinned Revit, else the first live one; null when there is none.</summary>
    public static SessionInfo? FindSession()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        int? pinned = PinnedProcessId();
        return pinned is { } pid ? sessions.FirstOrDefault(s => s.ProcessId == pid) : sessions.Count > 0 ? sessions[0] : null;
    }

    /// <summary>The session to drive; fails with the reason when it is not running.</summary>
    public static SessionInfo Session()
    {
        SessionInfo? session = FindSession();
        if (session is not null)
        {
            return session;
        }

        int? pinned = PinnedProcessId();
        throw new InvalidOperationException(pinned is { } pid
            ? "No BIMproxy session for Revit process " + pid.ToString(CultureInfo.InvariantCulture) + " (" + ProcessVariable + "): that Revit is not running or the add-in did not load."
            : "Revit 2027 must be running with the deployed Debug add-in.");
    }

    private static int? PinnedProcessId()
    {
        string? value = Environment.GetEnvironmentVariable(ProcessVariable);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) && pid > 0
            ? pid
            : throw new InvalidOperationException(ProcessVariable + " must be a process id, not '" + value + "'.");
    }
}
