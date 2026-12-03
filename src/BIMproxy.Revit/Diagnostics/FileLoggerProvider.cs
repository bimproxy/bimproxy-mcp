// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using BIMproxy.Transport;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Revit.Diagnostics;

/// <summary>
/// Local file logger of the add-in (<c>%LOCALAPPDATA%\BIMproxy\logs\addin-yyyyMMdd[-n].log</c>). Same rules as the server
/// log: one line per entry (control characters replaced), files roll at 10 MiB, 14 files are kept, the folder is
/// restricted to the current user, a failing formatter or disk never reaches Revit, and exception messages are never
/// written (the type only: messages and stack traces may embed model text or paths). Logs never contain model data or
/// tool arguments: those live in the audit journal only.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    /// <summary>Maximum size of one log file before rolling (10 MiB).</summary>
    public const long MaxFileBytes = 10L * 1024 * 1024;

    /// <summary>Number of log files kept on disk.</summary>
    public const int MaxRetainedFiles = 14;

    private const string FilePrefix = "addin-";
    private const string FileExtension = ".log";

    // One gate for every writer of the process: the provider and the direct callers (LogToDefault) share the same files.
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly Lazy<FileLoggerProvider> DefaultProvider = new(() => new FileLoggerProvider(DefaultDirectory));

    private readonly string _directory;
    private bool _prepared;
    private string? _lastPath;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="directory">Log folder.</param>
    public FileLoggerProvider(string directory)
    {
        _directory = directory;
        EnsureDirectory();
    }

    /// <summary>Gets the default log folder.</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy", "logs");

    /// <summary>
    /// Writes one entry to the default add-in log, with the same rules as the logger (one line, rolling, retention, ACL).
    /// For code that has no logger at hand. The message must never contain model text or exception messages.
    /// </summary>
    /// <param name="level">Level.</param>
    /// <param name="category">Category (a short name).</param>
    /// <param name="message">Fixed message.</param>
    public static void LogToDefault(LogLevel level, string category, string message)
    {
        DefaultProvider.Value.Write(FormatLine(DateTimeOffset.Now, level, category, 0, message, exception: null));
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to release: each write opens and closes the file.
    }

    internal static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value!.Length);
        foreach (char c in value)
        {
            _ = builder.Append(char.IsControl(c) && c != '\t' ? ' ' : c);
        }

        return builder.ToString();
    }

    internal static string FormatLine(DateTimeOffset now, LogLevel level, string category, int eventId, string message, Exception? exception)
    {
        var line = new StringBuilder(128 + message.Length);
        _ = line.Append(now.ToString("O", CultureInfo.InvariantCulture))
            .Append(' ').Append(level.ToString().ToUpperInvariant())
            .Append(' ').Append(SanitizeSingleLine(category))
            .Append(" [").Append(eventId.ToString(CultureInfo.InvariantCulture)).Append("] ")
            .Append(SanitizeSingleLine(message));
        if (exception is not null)
        {
            // The type only: messages and stack traces may embed model text (names, paths). Same rule as the server log.
            _ = line.Append(" (exception=").Append(exception.GetType().Name).Append(')');
        }

        _ = line.Append(Environment.NewLine);
        return line.ToString();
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

        string stem = fileName.Substring(FilePrefix.Length, fileName.Length - FilePrefix.Length - FileExtension.Length);
        if (stem.Length < 8
            || !DateTime.TryParseExact(stem.Substring(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
        {
            return false;
        }

        dateKey = (date.Year * 10000) + (date.Month * 100) + date.Day;
        if (stem.Length == 8)
        {
            return true;
        }

        if (stem[8] != '-' || stem.Length == 9 || stem.Length > 17)
        {
            return false;
        }

        // Plain digits only (no span overloads on .NET Framework): at most 8 digits cannot overflow.
        for (int i = 9; i < stem.Length; i++)
        {
            if (stem[i] is < '0' or > '9')
            {
                segment = 0;
                return false;
            }

            segment = (segment * 10) + (stem[i] - '0');
        }

        return segment >= 1;
    }

    private bool EnsureDirectory()
    {
        if (_prepared && Directory.Exists(_directory))
        {
            return true;
        }

        try
        {
            DirectoryInfo directory = Directory.CreateDirectory(_directory);
            try
            {
                CurrentUserAcl.ApplyToDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TransportException)
            {
                // No ACL support or not our folder: keep the inherited permissions (%LOCALAPPDATA%).
                _prepared = true;
                return true;
            }

            _prepared = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            // Logging must never break Revit; a lost log line is acceptable.
            return false;
        }
    }

    private void Write(string line)
    {
        byte[] payload = Utf8NoBom.GetBytes(line);
        string stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        lock (Gate)
        {
            try
            {
                if (!EnsureDirectory())
                {
                    return;
                }

                string path = SelectPath(stamp, payload.Length);
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush();
                }

                if (!string.Equals(path, _lastPath, StringComparison.Ordinal))
                {
                    _lastPath = path;
                    EnforceRetention();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
            {
                // Logging must never break Revit; a lost log line is acceptable.
            }
        }
    }

    private string SelectPath(string stamp, int incomingBytes)
    {
        int segment = 0;
        string path = PathFor(stamp, segment);
        while (new FileInfo(path) is { Exists: true } info && info.Length > 0 && info.Length + incomingBytes > MaxFileBytes)
        {
            segment++;
            path = PathFor(stamp, segment);
        }

        return path;
    }

    private string PathFor(string stamp, int segment) =>
        Path.Combine(_directory, FilePrefix + stamp + (segment == 0 ? string.Empty : "-" + segment.ToString(CultureInfo.InvariantCulture)) + FileExtension);

    private void EnforceRetention()
    {
        var entries = new List<(int DateKey, int Segment, string Path)>();
        foreach (string file in Directory.GetFiles(_directory, FilePrefix + "*" + FileExtension))
        {
            if (TryParseLogFileName(Path.GetFileName(file), out int dateKey, out int segment))
            {
                entries.Add((dateKey, segment, file));
            }
        }

        if (entries.Count <= MaxRetainedFiles)
        {
            return;
        }

        entries.Sort(static (a, b) =>
        {
            int byDate = b.DateKey.CompareTo(a.DateKey);
            return byDate != 0 ? byDate : b.Segment.CompareTo(a.Segment);
        });
        for (int i = MaxRetainedFiles; i < entries.Count; i++)
        {
            try
            {
                File.Delete(entries[i].Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Open elsewhere or not ours to delete: retried at the next roll.
            }
        }
    }

    private sealed class FileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || formatter is null)
            {
                return;
            }

            string message;
            try
            {
                message = formatter(state, exception);
            }
#pragma warning disable CA1031 // Logging boundary: a buggy formatter must never break Revit.
            catch (Exception)
#pragma warning restore CA1031
            {
                return;
            }

            _provider.Write(FormatLine(DateTimeOffset.Now, logLevel, _category, eventId.Id, message, exception));
        }
    }
}
