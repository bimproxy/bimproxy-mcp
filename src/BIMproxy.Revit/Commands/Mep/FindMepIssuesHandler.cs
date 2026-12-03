// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>find_mep_issues</c> (mep, Read): open connectors, unassigned elements and system mismatches.</summary>
public sealed class FindMepIssuesHandler : RevitToolHandler<FindMepIssuesRequest, FindMepIssuesResult>
{
    private static readonly BuiltInCategory[] MepCategories =
    [
        BuiltInCategory.OST_DuctCurves,
        BuiltInCategory.OST_FlexDuctCurves,
        BuiltInCategory.OST_PipeCurves,
        BuiltInCategory.OST_FlexPipeCurves,
        BuiltInCategory.OST_CableTray,
        BuiltInCategory.OST_Conduit,
        BuiltInCategory.OST_DuctFitting,
        BuiltInCategory.OST_PipeFitting,
        BuiltInCategory.OST_CableTrayFitting,
        BuiltInCategory.OST_ConduitFitting,
        BuiltInCategory.OST_DuctAccessory,
        BuiltInCategory.OST_PipeAccessory,
        BuiltInCategory.OST_DuctTerminal,
        BuiltInCategory.OST_MechanicalEquipment,
        BuiltInCategory.OST_PlumbingFixtures,
        BuiltInCategory.OST_Sprinklers,
        BuiltInCategory.OST_ElectricalEquipment,
        BuiltInCategory.OST_ElectricalFixtures,
        BuiltInCategory.OST_LightingFixtures,
    ];

    private const int MaxIssues = 5000;

    private readonly Paginator _paginator;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    public FindMepIssuesHandler(ToolHandlerServices services, Paginator paginator)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepAnalysisTools.FindMepIssues;

    /// <inheritdoc />
    protected override JsonTypeInfo<FindMepIssuesRequest> RequestTypeInfo => ContractsJsonContext.Default.FindMepIssuesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<FindMepIssuesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseFindMepIssuesResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override FindMepIssuesResult Execute(ToolCall<FindMepIssuesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        FindMepIssuesRequest request = toolCall.Request;
        HashSet<string> checks = Checks(request.Checks);
        if (request.ViewId is not null && request.LevelId is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'viewId' or 'levelId', not both.", "Omit both to check the whole model.");
        }

        using FilteredElementCollector scope = Scope(document, request);
        Transform toProject = AnalysisSupport.InternalToProject(document);
        var issues = new List<MepIssue>();
        var seenPairs = new HashSet<(long, long)>();
        int scanned = 0;
        bool truncated = false;
        foreach (Element element in scope)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            if (issues.Count >= MaxIssues)
            {
                truncated = true;
                break;
            }

            scanned++;
            List<Connector> connectors = MepSupport.ConnectorsOf(element).Where(MepSupport.IsPhysical).ToList();
            if (connectors.Count == 0)
            {
                continue;
            }

            ElementRef reference = RevitElements.ToRef(element);
            string category = MepSupport.CategoryOf(element);
            string role = MepSupport.RoleOf(element);
            if (checks.Contains(MepIssueKinds.OpenConnector) && role is "curve" or "fitting")
            {
                foreach (Connector connector in connectors.Where(c => c.ConnectorType == ConnectorType.End && !c.IsConnected))
                {
                    issues.Add(new MepIssue(MepIssueKinds.OpenConnector, reference, category, connector.Id, MepSupport.PositionOf(toProject, connector), null, "Connector not connected."));
                }
            }

            if (checks.Contains(MepIssueKinds.Unassigned)
                && connectors.Any(c => c.Domain != Domain.DomainCableTrayConduit)
                && connectors.All(c => c.MEPSystem is null))
            {
                issues.Add(new MepIssue(MepIssueKinds.Unassigned, reference, category, null, null, null, "The element belongs to no system."));
            }

            if (checks.Contains(MepIssueKinds.SystemMismatch))
            {
                long id = RevitElements.ToInt64(element.Id);
                foreach (Connector connector in connectors.Where(c => c.IsConnected && c.MEPSystem is not null))
                {
                    foreach (Connector peer in MepSupport.Peers(connector))
                    {
                        long otherId = RevitElements.ToInt64(peer.Owner.Id);
                        if (peer.MEPSystem is { } otherSystem && otherSystem.Id != connector.MEPSystem!.Id
                            && seenPairs.Add((Math.Min(id, otherId), Math.Max(id, otherId))))
                        {
                            issues.Add(new MepIssue(
                                MepIssueKinds.SystemMismatch,
                                reference,
                                category,
                                connector.Id,
                                MepSupport.PositionOf(toProject, connector),
                                RevitElements.ToRef(peer.Owner),
                                "Connected to an element of another system."));
                        }
                    }
                }
            }
        }

        if (truncated)
        {
            toolCall.Warn(
                "issues_truncated",
                "The search stopped after " + MaxIssues.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " issues: the list and the counts by kind cover the elements scanned so far. Narrow the scope with 'viewId' or 'levelId', or fix these first.");
        }

        issues = issues
            .OrderBy(i => i.Kind, StringComparer.Ordinal)
            .ThenBy(i => i.Element.Id)
            .ThenBy(i => i.ConnectorId ?? -1)
            .ToList();
        List<MepIssueCount> byKind = issues.GroupBy(i => i.Kind).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new MepIssueCount(g.Key, g.Count())).ToList();
        Page<MepIssue> page = Paginator.Paginate(issues, window, i => i);
        return new FindMepIssuesResult(page.Items, page.TotalCount, page.NextCursor, byKind, scanned);
    }

    private static HashSet<string> Checks(IReadOnlyList<string>? requested)
    {
        string[] all = [MepIssueKinds.OpenConnector, MepIssueKinds.Unassigned, MepIssueKinds.SystemMismatch];
        if (requested is null or { Count: 0 })
        {
            return [.. all];
        }

        foreach (string check in requested)
        {
            if (!all.Contains(check))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A value of 'checks' is unknown.", "Use 'open_connector', 'unassigned' or 'system_mismatch'.");
            }
        }

        return [.. requested];
    }

    private static FilteredElementCollector Scope(Document document, FindMepIssuesRequest request)
    {
        FilteredElementCollector collector;
        if (request.ViewId is { } viewId)
        {
            if (viewId <= 0 || document.GetElement(new ElementId(viewId)) is not View { IsTemplate: false } view)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of this document.", "Call list_views to find views.");
            }

            collector = new FilteredElementCollector(document, view.Id);
        }
        else
        {
            collector = new FilteredElementCollector(document);
        }

        FilteredElementCollector filtered = collector.WherePasses(new ElementMulticategoryFilter(MepCategories)).WhereElementIsNotElementType();
        if (request.LevelId is { } levelId)
        {
            if (levelId <= 0 || document.GetElement(new ElementId(levelId)) is not Level)
            {
                collector.Dispose();
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'levelId' is not a level of this document.", "Call list_levels to find levels.");
            }

            filtered = filtered.WherePasses(new ElementLevelFilter(new ElementId(levelId)));
        }

        return filtered;
    }
}
