// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Server.Diagnostics;

/// <summary>Configuration for <see cref="ServerFileLoggerProvider"/>.</summary>
internal sealed class ServerFileLoggerOptions
{
    /// <summary>Gets or sets the target log folder.</summary>
    public string Directory { get; init; } = ServerFileLoggerProvider.DefaultDirectory;

    /// <summary>Gets or sets the minimum log level written to the file sink.</summary>
    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;

    /// <summary>Gets or sets the maximum size in bytes of a single log file before rolling to a numbered segment.</summary>
    public long MaxFileBytes { get; init; } = ServerFileLoggerProvider.DefaultMaxFileBytes;

    /// <summary>Gets or sets the maximum number of server log files retained in the directory.</summary>
    public int MaxRetainedFiles { get; init; } = ServerFileLoggerProvider.DefaultMaxRetainedFiles;

    /// <summary>Gets or sets the UTC clock used for timestamps and daily rolling.</summary>
    public Func<DateTimeOffset> UtcClock { get; init; } = static () => DateTimeOffset.UtcNow;
}
