// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Reports;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Privacy;

namespace BIMproxy.Revit.Reports;

/// <summary>
/// Bridge of the Reports page to Revit: a link selects its elements and zooms on them, with the two calls of
/// <c>show_elements</c>, on Revit's main thread through the executor. Nothing is written to the model.
/// </summary>
public sealed class ReportLinkRunner : IReportLinkRunner
{
    private readonly IRevitExecutor _executor;

    /// <summary>Initializes a new instance.</summary>
    public ReportLinkRunner(IRevitExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    /// <inheritdoc />
    public async Task<ReportLinkResult> ShowAsync(string projectKey, IReadOnlyList<long> elementIds, CancellationToken cancellationToken)
    {
        try
        {
            return await _executor.InvokeAsync((app, _) => Show(app, projectKey, elementIds), cancellationToken).ConfigureAwait(false);
        }
        catch (BimproxyException)
        {
            // Revit is busy or in a mode that cannot change the screen: the link does nothing, the user can click again.
            return ReportLinkResult.NotShown;
        }
    }

    /// <inheritdoc />
    public async Task<ReportElementsState> CheckAsync(string projectKey, IReadOnlyList<long> elementIds, CancellationToken cancellationToken)
    {
        try
        {
            return await _executor.InvokeAsync((app, _) => Check(app, projectKey, elementIds), cancellationToken).ConfigureAwait(false);
        }
        catch (BimproxyException)
        {
            return new ReportElementsState(false, Array.Empty<long>());
        }
    }

    private static Document? Find(UIApplication app, string projectKey) =>
        app.Application.Documents.Cast<Document>().FirstOrDefault(d =>
            d.IsValidObject && !d.IsFamilyDocument && !d.IsLinked
            && string.Equals(SensitiveValueHarvester.ProjectKeyOf(d), projectKey, StringComparison.Ordinal));

    private static ReportElementsState Check(UIApplication app, string projectKey, IReadOnlyList<long> elementIds)
    {
        Document? document = Find(app, projectKey);
        if (document is null)
        {
            return new ReportElementsState(false, Array.Empty<long>());
        }

        return new ReportElementsState(true, elementIds.Where(id => document.GetElement(new ElementId(id)) is null).Distinct().ToList());
    }

    private static ReportLinkResult Show(UIApplication app, string projectKey, IReadOnlyList<long> elementIds)
    {
        Document? document = Find(app, projectKey);
        UIDocument? active = app.ActiveUIDocument;
        if (document is null || active is null || active.Document.CreationGUID != document.CreationGUID)
        {
            return ReportLinkResult.DocumentNotActive;
        }

        var ids = elementIds.Distinct()
            .Select(id => new ElementId(id))
            .Where(id => document.GetElement(id) is not null)
            .ToList();
        if (ids.Count == 0)
        {
            return ReportLinkResult.NothingToShow;
        }

        // Revit opens a modal question when no open view shows the elements: only ask for those the active view shows.
        using (var collector = new FilteredElementCollector(document, active.ActiveView.Id))
        {
            var visible = new HashSet<ElementId>(collector.WherePasses(new ElementIdSetFilter(ids)).ToElementIds());
            ids = ids.Where(visible.Contains).ToList();
        }

        if (ids.Count == 0)
        {
            return ReportLinkResult.NotShown;
        }

        try
        {
            active.ShowElements(ids);
            active.Selection.SetElementIds(ids);
            return ReportLinkResult.Shown;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.InvalidOperationException or Autodesk.Revit.Exceptions.ArgumentException)
        {
            return ReportLinkResult.NotShown;
        }
    }
}
