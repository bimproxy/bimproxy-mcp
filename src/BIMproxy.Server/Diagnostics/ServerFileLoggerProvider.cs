// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Threading;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Server.Diagnostics;

/// <summary>
/// Local structured file logger for the MCP server (<c>%LOCALAPPDATA%\BIMproxy\logs\server-YYYYMMDD.log</c>).
/// Writes strictly one line per entry (UTC timestamp, level, category, event id, message), rolls daily and by size,
/// enforces file retention, never writes to stdout, never logs exception messages, and tolerates I/O failures without
/// crashing the server.
/// </summary>
internal sealed class ServerFileLoggerProvider : ILoggerProvider
{
    /// <summary>Environment variable overriding the log directory (tests and diagnostics).</summary>
    public const string LogDirectoryVariable = "BIMPROXY_LOG_DIR";

    /// <summary>Environment variable configuring the server log level.</summary>
    public const string LogLevelVariable = "BIMPROXY_LOG_LEVEL";

    /// <summary>Default maximum size of a single log file before rolling (10 MiB).</summary>
    public const long DefaultMaxFileBytes = 10L * 1024 * 1024;

    /// <summary>Default number of server log files retained on disk.</summary>
    public const int DefaultMaxRetainedFiles = 14;

    private const string FilePrefix = "server-";
    private const string FileExtension = ".log";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly LogLevel _minimumLevel;
    private readonly long _maxFileBytes;
    private readonly int _maxRetainedFiles;
    private readonly Func<DateTimeOffset> _utcClock;

    private string? _currentDate;
    private int _currentSegment;
    private string? _lastWrittenPath;
    private bool _directoryPrepared;
    private int _disposed;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="options">Logger options.</param>
    public ServerFileLoggerProvider(ServerFileLoggerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFileBytes must be positive.");
        }

        if (options.MaxRetainedFiles <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRetainedFiles must be positive.");
        }

        _directory = options.Directory ?? DefaultDirectory;
        _minimumLevel = options.MinimumLevel;
        _maxFileBytes = options.MaxFileBytes;
        _maxRetainedFiles = options.MaxRetainedFiles;
        _utcClock = options.UtcClock ?? (static () => DateTimeOffset.UtcNow);

        TryEnsureDirectory();
    }

    /// <summary>Gets the default log directory (<c>%LOCALAPPDATA%\BIMproxy\logs</c>).</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy", "logs");

    /// <summary>Resolves the log directory from an explicit override, <see cref="LogDirectoryVariable"/>, or the default path.</summary>
    /// <param name="overrideDirectory">Optional explicit override.</param>
    /// <returns>The resolved directory path.</returns>
    public static string ResolveDirectory(string? overrideDirectory = null)
    {
        string? candidate = overrideDirectory ?? Environment.GetEnvironmentVariable(LogDirectoryVariable);
        return string.IsNullOrWhiteSpace(candidate) ? DefaultDirectory : candidate.Trim();
    }

    /// <summary>Parses a <see cref="LogLevel"/> string, falling back to <see cref="LogLevel.Information"/> on missing or invalid input.</summary>
    /// <param name="value">Raw level value.</param>
    /// <returns>The parsed log level.</returns>
    public static LogLevel ParseLogLevel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return LogLevel.Information;
        }

        string trimmed = value.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return LogLevel.Information;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out LogLevel parsed) && Enum.IsDefined(parsed)
            ? parsed
            : LogLevel.Information;
    }

    /// <summary>Resolves the server log level from <see cref="LogLevelVariable"/> (default <see cref="LogLevel.Information"/>).</summary>
    /// <param name="overrideLevel">Optional explicit override.</param>
    /// <returns>The resolved log level.</returns>
    public static LogLevel ResolveLogLevel(string? overrideLevel = null) =>
        ParseLogLevel(overrideLevel ?? Environment.GetEnvironmentVariable(LogLevelVariable));

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) =>
        new FileLogger(this, SanitizeSingleLine(categoryName));

    /// <inheritdoc />
    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    internal static bool TryParseLogFileName(string fileName, out int dateKey, out int segment)
    {
        dateKey = 0;
        segment = 0;

        if (!fileName.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> stem = fileName.AsSpan(FilePrefix.Length, fileName.Length - FilePrefix.Length - FileExtension.Length);
        if (stem.Length < 8)
        {
            return false;
        }

        ReadOnlySpan<char> datePart = stem[..8];
        if (!DateTime.TryParseExact(datePart, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
        {
            return false;
        }

        dateKey = (date.Year * 10000) + (date.Month * 100) + date.Day;

        if (stem.Length == 8)
        {
            segment = 0;
            return true;
        }

        if (stem[8] != '-' || stem.Length == 9)
        {
            return false;
        }

        ReadOnlySpan<char> segmentPart = stem[9..];
        if (segmentPart[0] == '0'
            || !int.TryParse(segmentPart, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedSegment)
            || parsedSegment < 1)
        {
            return false;
        }

        segment = parsedSegment;
        return true;
    }

    internal static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.IndexOfAny(['\r', '\n']) < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\r')
            {
                if (i + 1 < value.Length && value[i + 1] == '\n')
                {
                    i++;
                }

                builder.Append(' ');
            }
            else if (c == '\n')
            {
                builder.Append(' ');
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private void WriteEntry(DateTimeOffset utcNow, string line)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        byte[] payload = Utf8NoBom.GetBytes(line);
        string dateStamp = utcNow.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                if (!TryEnsureDirectory())
                {
                    return;
                }

                string path = SelectTargetPath(dateStamp, payload.Length);
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush();
                }

                if (!string.Equals(path, _lastWrittenPath, StringComparison.Ordinal))
                {
                    _lastWrittenPath = path;
                    EnforceRetention();
                }
            }
            catch (IOException)
            {
                // Logging failures must never crash the MCP server.
            }
            catch (UnauthorizedAccessException)
            {
                // Logging failures must never crash the MCP server.
            }
            catch (ArgumentException)
            {
                // Invalid path or characters in BIMPROXY_LOG_DIR must never crash the server.
            }
            catch (NotSupportedException)
            {
                // Unsupported path syntax must never crash the server.
            }
            catch (SecurityException)
            {
                // Security restrictions on the log path must never crash the server.
            }
        }
    }

    private bool TryEnsureDirectory()
    {
        if (_directoryPrepared && Directory.Exists(_directory))
        {
            return true;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(_directory))
            {
                return false;
            }

            DirectoryInfo directory = Directory.CreateDirectory(_directory);
            TryApplyUserOnlyAcl(directory);
            _directoryPrepared = true;
            return true;
        }
        catch (IOException)
        {
            // Target path may be a file or on an unavailable volume: tolerate and drop logs.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Unwritable directory: tolerate and drop logs.
            return false;
        }
        catch (ArgumentException)
        {
            // Invalid path syntax: tolerate and drop logs.
            return false;
        }
        catch (NotSupportedException)
        {
            // Unsupported path syntax: tolerate and drop logs.
            return false;
        }
        catch (SecurityException)
        {
            // Security restriction: tolerate and drop logs.
            return false;
        }
    }

    private static void TryApplyUserOnlyAcl(DirectoryInfo directory)
    {
        try
        {
            CurrentUserAcl.ApplyToDirectory(directory);
        }
        catch (IOException)
        {
            // Filesystem without ACL support or TransportException resolving SID: inherit parent permissions (%LOCALAPPDATA%).
        }
        catch (UnauthorizedAccessException)
        {
            // Cannot change ACL on existing directory: keep existing permissions.
        }
        catch (PlatformNotSupportedException)
        {
            // Non-Windows platform: inherit parent permissions.
        }
        catch (InvalidOperationException)
        {
            // ACL operation unavailable: inherit parent permissions.
        }
    }

    private string SelectTargetPath(string dateStamp, int incomingBytes)
    {
        if (!string.Equals(_currentDate, dateStamp, StringComparison.Ordinal))
        {
            _currentDate = dateStamp;
            _currentSegment = FindHighestSegmentForDate(dateStamp);
        }

        string path = BuildFilePath(dateStamp, _currentSegment);
        while (TryGetExistingLength(path, out long length) && length > 0 && length + incomingBytes > _maxFileBytes)
        {
            _currentSegment++;
            path = BuildFilePath(dateStamp, _currentSegment);
        }

        return path;
    }

    private int FindHighestSegmentForDate(string dateStamp)
    {
        if (!DateTime.TryParseExact(dateStamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
        {
            return 0;
        }

        int targetDateKey = (parsed.Year * 10000) + (parsed.Month * 100) + parsed.Day;
        int highest = 0;

        try
        {
            foreach (string file in Directory.GetFiles(_directory, FilePrefix + dateStamp + "*" + FileExtension))
            {
                string name = Path.GetFileName(file);
                if (TryParseLogFileName(name, out int dateKey, out int segment)
                    && dateKey == targetDateKey
                    && segment > highest)
                {
                    highest = segment;
                }
            }
        }
        catch (IOException)
        {
            // Directory enumeration failed: start at segment 0.
        }
        catch (UnauthorizedAccessException)
        {
            // Directory enumeration denied: start at segment 0.
        }

        return highest;
    }

    private string BuildFilePath(string dateStamp, int segment)
    {
        string fileName = segment == 0
            ? FilePrefix + dateStamp + FileExtension
            : FilePrefix + dateStamp + "-" + segment.ToString(CultureInfo.InvariantCulture) + FileExtension;
        return Path.Combine(_directory, fileName);
    }

    private static bool TryGetExistingLength(string path, out long length)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                length = 0;
                return false;
            }

            length = info.Length;
            return true;
        }
        catch (IOException)
        {
            length = 0;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            length = 0;
            return false;
        }
    }

    private void EnforceRetention()
    {
        try
        {
            var entries = new List<(int DateKey, int Segment, string Path)>();
            foreach (string file in Directory.GetFiles(_directory, FilePrefix + "*" + FileExtension))
            {
                string name = Path.GetFileName(file);
                if (TryParseLogFileName(name, out int dateKey, out int segment))
                {
                    entries.Add((dateKey, segment, file));
                }
            }

            if (entries.Count <= _maxRetainedFiles)
            {
                return;
            }

            // Newest first by (date, segment); delete anything older than the retention window.
            entries.Sort(static (a, b) =>
            {
                int dateComparison = b.DateKey.CompareTo(a.DateKey);
                return dateComparison != 0 ? dateComparison : b.Segment.CompareTo(a.Segment);
            });

            for (int i = _maxRetainedFiles; i < entries.Count; i++)
            {
                TryDeleteFile(entries[i].Path);
            }
        }
        catch (IOException)
        {
            // Retention failure must never crash the server.
        }
        catch (UnauthorizedAccessException)
        {
            // Retention failure must never crash the server.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // File may be open by another reader/process: skip and retry on next rollover.
        }
        catch (UnauthorizedAccessException)
        {
            // File cannot be removed by current user: skip.
        }
    }

    private sealed class FileLogger : ILogger
    {
        private readonly ServerFileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(ServerFileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && logLevel >= _provider._minimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || formatter is null)
            {
                return;
            }

            string rawMessage;
            try
            {
                rawMessage = formatter(state, exception);
            }
#pragma warning disable CA1031 // Logging boundary: a buggy log formatter must never crash the MCP server.
            catch (Exception)
#pragma warning restore CA1031
            {
                return;
            }

            DateTimeOffset utcNow = _provider._utcClock().ToUniversalTime();
            string message = SanitizeSingleLine(rawMessage);

            var line = new StringBuilder(128 + message.Length);
            line.Append(utcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))
                .Append(' ').Append(logLevel.ToString().ToUpperInvariant())
                .Append(' ').Append(_category)
                .Append(" [").Append(eventId.Id.ToString(CultureInfo.InvariantCulture)).Append("] ")
                .Append(message);

            // Never log exception messages or stack traces: they may contain model text or paths.
            if (exception is not null)
            {
                line.Append(" (exception=").Append(exception.GetType().Name).Append(')');
            }

            line.Append(Environment.NewLine);
            _provider.WriteEntry(utcNow, line.ToString());
        }
    }
}
