// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;

namespace BIMproxy.Server.Diagnostics;

/// <summary>Configures MCP server logging: stderr console sink plus local rolling file sink, never stdout.</summary>
internal static class ServerLogging
{
    /// <summary>Configures stderr and local file logging on the given builder.</summary>
    /// <param name="logging">The logging builder.</param>
    /// <param name="logDirectoryOverride">Optional log directory override.</param>
    /// <param name="logLevelOverride">Optional log level override.</param>
    public static void Configure(ILoggingBuilder logging, string? logDirectoryOverride = null, string? logLevelOverride = null)
    {
        LogLevel level = ServerFileLoggerProvider.ResolveLogLevel(logLevelOverride);
        string directory = ServerFileLoggerProvider.ResolveDirectory(logDirectoryOverride);

        // stdout carries the MCP protocol: every log goes to stderr and the local file sink.
        logging.ClearProviders();
        logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        logging.AddProvider(new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = directory,
            MinimumLevel = level,
        }));
        logging.SetMinimumLevel(level);

        // Third-party MCP transport logs may include raw JSON-RPC payloads at Debug/Trace level.
        // Keep them at Information minimum so arguments and results never leak into local logs.
        logging.AddFilter("ModelContextProtocol", categoryLevel => categoryLevel >= LogLevel.Information && categoryLevel >= level);
    }
}
