// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Reports;

namespace BIMproxy.Core.Presentation;

/// <summary>One report in the list of the Reports page, with the real names restored.</summary>
/// <param name="Id">Report id</param>
/// <param name="ProjectKey">Project of the report</param>
/// <param name="Title">Title to display</param>
/// <param name="Summary">Summary to display</param>
/// <param name="Outcome">How the task ended</param>
/// <param name="At">When the report was left</param>
public sealed record ReportRow(string Id, string ProjectKey, string Title, string Summary, ReportOutcome Outcome, DateTimeOffset At);

/// <summary>An open report: the body to display and what is known about the elements it names.</summary>
/// <param name="Row">The report</param>
/// <param name="Document">The body, real names restored</param>
/// <param name="MissingIds">Linked ids that are no longer elements (struck through)</param>
/// <param name="DocumentOpen">Whether the model of the report is open, so that <paramref name="MissingIds"/> is known</param>
public sealed record ReportDetail(ReportRow Row, ReportDocument Document, IReadOnlyCollection<long> MissingIds, bool DocumentOpen);

/// <summary>What a click on a link told the user, if it could not show the elements.</summary>
public enum ReportPageNotice
{
    /// <summary>Nothing to say.</summary>
    None,

    /// <summary>The model of the report is not the active document.</summary>
    DocumentNotActive,

    /// <summary>The elements no longer exist.</summary>
    ElementsMissing,

    /// <summary>Revit could not show them now.</summary>
    NotShown,
}

/// <summary>Pure helpers of the Reports page.</summary>
public static class ReportPresenter
{
    /// <summary>Formats the time of a report: the hour today, the date and hour on another day.</summary>
    public static string FormatTime(DateTimeOffset at, DateTimeOffset now, CultureInfo culture)
    {
        DateTimeOffset local = at.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? local.ToString("t", culture)
            : local.ToString("g", culture);
    }
}

/// <summary>
/// State of the Reports page, free of any UI type: the reports newest first with the real names restored from the
/// alias table of their project, the open report, and the links. The stored reports are never changed.
/// </summary>
public sealed class ReportsPageModel : IDisposable
{
    private readonly object _gate = new();
    private readonly IReportStore _store;
    private readonly IReportLinkRunner _runner;
    private readonly IAliasTableProvider _aliases;
    private List<ReportRow> _rows = [];
    private ReportDetail? _detail;
    private ReportPageNotice _notice;
    private int _generation;
    private bool _disposed;

    /// <summary>Initializes a new instance and reads the store.</summary>
    public ReportsPageModel(IReportStore store, IReportLinkRunner runner, IAliasTableProvider aliases)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _aliases = aliases ?? throw new ArgumentNullException(nameof(aliases));
        _store.Changed += OnStoreChanged;
        Rebuild(keepSelection: false);
    }

    /// <summary>Raised, on any thread, when the list, the open report or the notice changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the reports, newest first.</summary>
    public IReadOnlyList<ReportRow> Rows
    {
        get
        {
            lock (_gate)
            {
                return _rows;
            }
        }
    }

    /// <summary>Gets the open report, or null.</summary>
    public ReportDetail? Detail
    {
        get
        {
            lock (_gate)
            {
                return _detail;
            }
        }
    }

    /// <summary>Gets what the last click on a link could not do.</summary>
    public ReportPageNotice Notice
    {
        get
        {
            lock (_gate)
            {
                return _notice;
            }
        }
    }

    /// <summary>Opens a report (null closes it) and looks up which of its elements still exist.</summary>
    public async Task SelectAsync(string? reportId, CancellationToken cancellationToken = default)
    {
        int generation;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            generation = ++_generation;
            _notice = ReportPageNotice.None;
            _detail = reportId is null ? null : Open(_rows.FirstOrDefault(r => string.Equals(r.Id, reportId, StringComparison.Ordinal)));
        }

        Changed?.Invoke(this, EventArgs.Empty);
        await CheckElementsAsync(generation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clicks a link: selects its elements in Revit and zooms on them.</summary>
    public async Task ShowAsync(IReadOnlyList<long> elementIds, CancellationToken cancellationToken = default)
    {
        ReportDetail? detail = Detail;
        if (detail is null || elementIds is null || elementIds.Count == 0)
        {
            return;
        }

        ReportLinkResult result = await _runner.ShowAsync(detail.Row.ProjectKey, elementIds, cancellationToken).ConfigureAwait(false);
        int generation;
        lock (_gate)
        {
            if (_disposed || !string.Equals(_detail?.Row.Id, detail.Row.Id, StringComparison.Ordinal))
            {
                return;
            }

            generation = ++_generation;
            _notice = result switch
            {
                ReportLinkResult.DocumentNotActive => ReportPageNotice.DocumentNotActive,
                ReportLinkResult.NothingToShow => ReportPageNotice.ElementsMissing,
                ReportLinkResult.NotShown => ReportPageNotice.NotShown,
                _ => ReportPageNotice.None,
            };
        }

        Changed?.Invoke(this, EventArgs.Empty);

        // The elements may have been deleted since the page was opened.
        await CheckElementsAsync(generation, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _store.Changed -= OnStoreChanged;
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        int generation = Rebuild(keepSelection: true);
        Changed?.Invoke(this, EventArgs.Empty);
        if (generation >= 0)
        {
            _ = CheckElementsAsync(generation, CancellationToken.None);
        }
    }

    // Rebuilds the rows; returns the generation to check the elements of the open report for, or -1 when none is open.
    private int Rebuild(bool keepSelection)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return -1;
            }

            _rows = _store.List().Select(ToRow).ToList();
            string? selected = keepSelection ? _detail?.Row.Id : null;
            ReportRow? row = _rows.FirstOrDefault(r => string.Equals(r.Id, selected, StringComparison.Ordinal)) ?? (_rows.Count > 0 ? _rows[0] : null);
            _detail = Open(row);
            _notice = ReportPageNotice.None;
            return _detail is null ? -1 : ++_generation;
        }
    }

    private ReportRow ToRow(TaskReport report)
    {
        AliasTable table = _aliases.GetTable(report.ProjectKey);
        return new ReportRow(
            report.Id,
            report.ProjectKey,
            ReportDisplay.RestoreAliases(report.Title, table),
            ReportDisplay.RestoreAliases(report.Summary, table),
            report.Outcome,
            report.At);
    }

    private ReportDetail? Open(ReportRow? row)
    {
        TaskReport? report = row is null ? null : _store.Find(row.Id);
        if (row is null || report is null)
        {
            return null;
        }

        AliasTable table = _aliases.GetTable(report.ProjectKey);
        ReportDocument document = ReportDisplay.Map(ReportMarkdown.Parse(report.Body), text => ReportDisplay.RestoreAliases(text, table));
        return new ReportDetail(row, document, [], DocumentOpen: false);
    }

    private async Task CheckElementsAsync(int generation, CancellationToken cancellationToken)
    {
        ReportDetail? detail = Detail;
        if (detail is null)
        {
            return;
        }

        IReadOnlyList<long> ids = ReportMarkdown.ElementIds(detail.Document);
        if (ids.Count == 0)
        {
            return;
        }

        ReportElementsState state;
        try
        {
            state = await _runner.CheckAsync(detail.Row.ProjectKey, ids, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || generation != _generation || _detail is null || !string.Equals(_detail.Row.Id, detail.Row.Id, StringComparison.Ordinal))
            {
                return;
            }

            _detail = _detail with { MissingIds = state.Missing, DocumentOpen = state.DocumentOpen };
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
