// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BIMproxy.Contracts;

namespace BIMproxy.Core.Reports;

/// <summary>The reports left by the AI, newest first.</summary>
public interface IReportStore
{
    /// <summary>Raised when a report is added, replaced or removed.</summary>
    event EventHandler? Changed;

    /// <summary>Adds a report, or replaces the one with the same project and task id.</summary>
    TaskReport Put(string projectKey, string taskId, string title, ReportOutcome outcome, string summary, string body);

    /// <summary>Gets every report, newest first.</summary>
    IReadOnlyList<TaskReport> List();

    /// <summary>Gets a report by id, or null.</summary>
    TaskReport? Find(string id);
}

/// <summary>
/// Reports kept on the user's disk beside the audit journal, under the same retention (ADR 0009, ADR 0037 section 5).
/// One file per report; the text is stored as received, aliases included.
/// </summary>
public sealed class ReportStore : IReportStore
{
    /// <summary>Most reports kept; the oldest go first.</summary>
    public const int MaxReports = 500;

    private readonly object _gate = new();
    private readonly Dictionary<string, TaskReport> _reports = new(StringComparer.Ordinal);
    private readonly string? _directory;
    private readonly TimeSpan _retention;
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>Initializes a new instance and loads the reports of the folder.</summary>
    /// <param name="directory">Storage folder, or null to keep the reports in memory only</param>
    /// <param name="retentionDays">Days a report is kept; zero or less keeps it for ever</param>
    /// <param name="clock">Clock; the system clock when null</param>
    public ReportStore(string? directory, int retentionDays, Func<DateTimeOffset>? clock = null)
    {
        _directory = directory;
        _retention = retentionDays > 0 ? TimeSpan.FromDays(retentionDays) : TimeSpan.Zero;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Load();
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>Gets the default folder: <c>%LOCALAPPDATA%\BIMproxy\reports</c>.</summary>
    public static string DefaultDirectory => BimproxyPaths.Combine("reports");

    /// <summary>Gets the id of the report of a project and a task.</summary>
    public static string IdOf(string projectKey, string taskId)
    {
        byte[] hash = SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes(projectKey + "\n" + taskId));
        var id = new StringBuilder("rpt-");
        for (int i = 0; i < 6; i++)
        {
            _ = id.Append(hash[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }

        return id.ToString();
    }

    /// <inheritdoc />
    public TaskReport Put(string projectKey, string taskId, string title, ReportOutcome outcome, string summary, string body)
    {
        var report = new TaskReport(IdOf(projectKey, taskId), taskId, projectKey, title, outcome, summary, body, _clock());
        var removed = new List<string>();
        lock (_gate)
        {
            _reports[report.Id] = report;
            foreach (TaskReport old in _reports.Values.Where(IsExpired).Concat(_reports.Values.OrderByDescending(r => r.At).Skip(MaxReports)).ToList())
            {
                if (_reports.Remove(old.Id))
                {
                    removed.Add(old.Id);
                }
            }

            Save(report);
        }

        foreach (string id in removed)
        {
            Delete(id);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return report;
    }

    /// <inheritdoc />
    public IReadOnlyList<TaskReport> List()
    {
        lock (_gate)
        {
            return _reports.Values.OrderByDescending(r => r.At).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
        }
    }

    /// <inheritdoc />
    public TaskReport? Find(string id)
    {
        lock (_gate)
        {
            return _reports.TryGetValue(id, out TaskReport? report) ? report : null;
        }
    }

    private bool IsExpired(TaskReport report) => _retention > TimeSpan.Zero && _clock() - report.At > _retention;

    private void Load()
    {
        if (_directory is null || !Directory.Exists(_directory))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(_directory, "rpt-*.json"))
        {
            try
            {
                StoredReport? stored = JsonSerializer.Deserialize(File.ReadAllBytes(path), ReportJsonContext.Default.StoredReport);
                if (stored is { Version: 1 } && ReportOutcomes.TryParse(stored.Outcome, out ReportOutcome outcome)
                    && !string.IsNullOrEmpty(stored.ProjectKey) && !string.IsNullOrEmpty(stored.TaskId)
                    && string.Equals(IdOf(stored.ProjectKey, stored.TaskId), Path.GetFileNameWithoutExtension(path), StringComparison.Ordinal))
                {
                    var report = new TaskReport(
                        IdOf(stored.ProjectKey, stored.TaskId), stored.TaskId, stored.ProjectKey, stored.Title ?? string.Empty, outcome, stored.Summary ?? string.Empty, stored.Body ?? string.Empty, stored.At);
                    if (IsExpired(report))
                    {
                        Delete(report.Id);
                    }
                    else
                    {
                        _reports[report.Id] = report;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A damaged or locked file is left alone: the next report with that id overwrites it.
                _ = ex;
            }
        }

        foreach (TaskReport extra in _reports.Values.OrderByDescending(r => r.At).Skip(MaxReports).ToList())
        {
            _ = _reports.Remove(extra.Id);
            Delete(extra.Id);
        }
    }

    private void Save(TaskReport report)
    {
        if (_directory is null)
        {
            return;
        }

        try
        {
            _ = Directory.CreateDirectory(_directory);
            string path = Path.Combine(_directory, report.Id + ".json");
            string temporary = path + ".tmp";
            var stored = new StoredReport(1, report.TaskId, report.ProjectKey, report.Title, ReportOutcomes.NameOf(report.Outcome), report.Summary, report.Body, report.At);
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(stored, ReportJsonContext.Default.StoredReport));
            if (File.Exists(path))
            {
                File.Replace(temporary, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporary, path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The report stays available for this session; only its copy on disk is missing.
            _ = ex;
        }
    }

    private void Delete(string id)
    {
        if (_directory is null)
        {
            return;
        }

        try
        {
            File.Delete(Path.Combine(_directory, id + ".json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = ex;
        }
    }
}

internal sealed record StoredReport(int Version, string TaskId, string ProjectKey, string? Title, string Outcome, string? Summary, string? Body, DateTimeOffset At);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StoredReport))]
internal sealed partial class ReportJsonContext : JsonSerializerContext;
