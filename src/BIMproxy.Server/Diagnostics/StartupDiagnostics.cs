// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Server.Diagnostics;

/// <summary>
/// Start-up diagnostic line: where this server runs from and which version it is. A server found below a
/// packaged app's <c>Packages\...\LocalCache</c> folder is a private copy that shadows the real install. Log
/// only, no network.
/// </summary>
internal static partial class StartupDiagnostics
{
    /// <summary>Logs the server path and version, plus a warning when the path is a packaged-app private copy.</summary>
    public static void Log(ILogger logger)
    {
        string path = AppContext.BaseDirectory;
        string version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        LogStarted(logger, version, path);
        if (IsPackagedPrivateCopy(path))
        {
            LogPrivateCopy(logger, path);
        }
    }

    [LoggerMessage(EventId = 3101, Level = LogLevel.Information, Message = "BIMproxy server {Version} started from {Path}")]
    private static partial void LogStarted(ILogger logger, string version, string path);

    [LoggerMessage(EventId = 3102, Level = LogLevel.Warning, Message = "This server runs from a private copy inside a packaged app ({Path}). It may shadow the real install in the BIMproxy server folder under LocalAppData; run the BIMproxy setup again from a normal window.")]
    private static partial void LogPrivateCopy(ILogger logger, string path);

    /// <summary>True when the path lies below <c>Packages\&lt;package&gt;\LocalCache</c>.</summary>
    public static bool IsPackagedPrivateCopy(string path)
    {
        string[] parts = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 2 < parts.Length; i++)
        {
            if (string.Equals(parts[i], "Packages", StringComparison.OrdinalIgnoreCase)
                && string.Equals(parts[i + 2], "LocalCache", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
