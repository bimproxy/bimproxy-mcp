// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Reports;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.UI;

namespace BIMproxy.Revit.Dev;

/// <summary>
/// Debug-only reads of the task reports, for the integration tests and the evaluation checks (never shipped):
/// <c>list</c> (what is stored, how the panel displays it, and the two totals the evaluation task checks), <c>panel</c> (what the Reports page shows),
/// <c>click</c> (a link, through the panel command) and <c>clear</c> (forgets the reports of a task id).
/// </summary>
internal sealed class ReportsDevMethod
{
    private readonly IReportStore _store;
    private readonly IReportLinkRunner _links;
    private readonly IAliasTableProvider _aliases;
    private readonly IRevitExecutor _executor;
    private readonly PanelViewModel _panel;
    private readonly Dispatcher _uiDispatcher;

    public ReportsDevMethod(IReportStore store, IReportLinkRunner links, IAliasTableProvider aliases, IRevitExecutor executor, PanelViewModel panel, Dispatcher uiDispatcher)
    {
        _store = store;
        _links = links;
        _aliases = aliases;
        _executor = executor;
        _panel = panel;
        _uiDispatcher = uiDispatcher;
    }

    public async Task<JsonElement> HandleAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        DevReportsParams request = parameters.Deserialize(ReportsDevJsonContext.Default.DevReportsParams) ?? new DevReportsParams();
        DevReportsResult result = request.Action switch
        {
            "panel" => await PanelAsync(request).ConfigureAwait(false),
            "click" => await ClickAsync(request, cancellationToken).ConfigureAwait(false),
            _ => await ListAsync(cancellationToken).ConfigureAwait(false),
        };
        return JsonSerializer.SerializeToElement(result, ReportsDevJsonContext.Default.DevReportsResult);
    }

    private async Task<DevReportsResult> ListAsync(CancellationToken cancellationToken)
    {
        var reports = new List<DevReportInfo>();
        foreach (TaskReport report in _store.List())
        {
            AliasTable table = _aliases.GetTable(report.ProjectKey);
            ReportDocument stored = ReportMarkdown.Parse(report.Body);
            IReadOnlyList<long> ids = ReportMarkdown.ElementIds(stored);
            ReportElementsState state = await _links.CheckAsync(report.ProjectKey, ids, cancellationToken).ConfigureAwait(false);
            string displayed = ReportDisplay.PlainText(ReportDisplay.Map(stored, text => ReportDisplay.RestoreAliases(text, table)));
            reports.Add(new DevReportInfo(
                report.Id,
                report.TaskId,
                ReportOutcomes.NameOf(report.Outcome),
                report.Title,
                report.Summary,
                report.Body,
                ReportDisplay.RestoreAliases(report.Title, table),
                displayed,
                ids,
                ids.Where(id => !state.Missing.Contains(id)).ToList()));
        }

        int completed = reports.Count(r => r.Outcome == "completed");
        int resolved = reports.Where(r => r.Outcome == "completed").Sum(r => r.ResolvedIds.Count);
        return new DevReportsResult(reports, null, null, null, null, null, completed, resolved);
    }

    private async Task<DevReportsResult> PanelAsync(DevReportsParams request)
    {
        return await _uiDispatcher.InvokeAsync(() =>
        {
            _panel.SelectedPage = BIMproxy.Core.Presentation.ExpandedPage.Reports;
            if (request.ReportId is { Length: > 0 } id)
            {
                _panel.SelectedReportItem = _panel.ReportItems.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            }

            return Snapshot(_panel);
        }).Task.ConfigureAwait(false);
    }

    private async Task<DevReportsResult> ClickAsync(DevReportsParams request, CancellationToken cancellationToken)
    {
        IReadOnlyList<long> ids = request.ElementIds ?? [];
        await _uiDispatcher.InvokeAsync(() => _panel.ReportLinkCommand.Execute(ids)).Task.ConfigureAwait(false);

        // The click runs on Revit's main thread: wait until the selection is what the link names, or give up.
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        IReadOnlyList<long> selected;
        do
        {
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            selected = await _executor.InvokeAsync(
                (app, _) => app.ActiveUIDocument is { } active ? active.Selection.GetElementIds().Select(i => i.Value).OrderBy(i => i).ToList() : [],
                cancellationToken).ConfigureAwait(false);
        }
        while (DateTime.UtcNow < deadline && !selected.SequenceEqual(ids.OrderBy(i => i)));

        DevReportsResult panel = await _uiDispatcher.InvokeAsync(() => Snapshot(_panel)).Task.ConfigureAwait(false);
        return panel with { Selection = selected };
    }

    private static DevReportsResult Snapshot(PanelViewModel panel) => new(
        null,
        panel.ReportItems.Select(item => new DevReportRow(item.Id, item.Title, item.Summary, item.StateLabel)).ToList(),
        panel.SelectedReportItem?.Id,
        panel.ReportBody is { } body ? ReportDisplay.PlainText(body) : null,
        panel.ReportMissingIds?.ToList(),
        null);
}

internal sealed record DevReportsParams(string? Action = null, string? ReportId = null, IReadOnlyList<long>? ElementIds = null);

internal sealed record DevReportInfo(
    string Id,
    string TaskId,
    string Outcome,
    string Title,
    string Summary,
    string Body,
    string DisplayTitle,
    string DisplayText,
    IReadOnlyList<long> LinkIds,
    IReadOnlyList<long> ResolvedIds);

internal sealed record DevReportRow(string Id, string Title, string Summary, string StateLabel);

internal sealed record DevReportsResult(
    IReadOnlyList<DevReportInfo>? Reports,
    IReadOnlyList<DevReportRow>? Rows,
    string? SelectedId,
    string? DisplayedText,
    IReadOnlyList<long>? MissingIds,
    IReadOnlyList<long>? Selection,
    int? CompletedReports = null,
    int? ResolvedLinksOfCompleted = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DevReportsParams))]
[JsonSerializable(typeof(DevReportsResult))]
internal sealed partial class ReportsDevJsonContext : JsonSerializerContext;
#endif
