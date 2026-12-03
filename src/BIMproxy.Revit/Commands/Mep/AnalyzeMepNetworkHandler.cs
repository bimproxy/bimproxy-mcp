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

/// <summary>Handler for <c>analyze_mep_network</c> (mep, Read): walks connected elements and summarizes the graph.</summary>
public sealed class AnalyzeMepNetworkHandler : RevitToolHandler<AnalyzeMepNetworkRequest, AnalyzeMepNetworkResult>
{
    private const int DefaultMaxElements = 2000;
    private const int MaxMaxElements = 5000;
    private const int MaxOpenEnds = 100;

    private readonly Paginator _paginator;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    public AnalyzeMepNetworkHandler(ToolHandlerServices services, Paginator paginator)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepAnalysisTools.AnalyzeMepNetwork;

    /// <inheritdoc />
    protected override JsonTypeInfo<AnalyzeMepNetworkRequest> RequestTypeInfo => ContractsJsonContext.Default.AnalyzeMepNetworkRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<AnalyzeMepNetworkResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseAnalyzeMepNetworkResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override AnalyzeMepNetworkResult Execute(ToolCall<AnalyzeMepNetworkRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        AnalyzeMepNetworkRequest request = toolCall.Request;
        if ((request.SystemId is null) == (request.ElementId is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'systemId' or 'elementId'.", "Find systems with list_mep_systems.");
        }

        int cap = request.MaxElements ?? DefaultMaxElements;
        if (cap is < 1 or > MaxMaxElements)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'maxElements' must be between 1 and 5000.", "Use a smaller walk, or start from an element.");
        }

        var seeds = new List<Element>();
        HashSet<long>? allowed = null;
        if (request.SystemId is { } systemId)
        {
            if (systemId <= 0 || document.GetElement(new ElementId(systemId)) is not MEPSystem system)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'systemId' is not an MEP system of this document.", "Call list_mep_systems to find system ids.");
            }

            if (system is not (Autodesk.Revit.DB.Mechanical.MechanicalSystem or Autodesk.Revit.DB.Plumbing.PipingSystem))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Only duct and piping systems can be walked: an electrical circuit has no connector network.",
                    "Pass the 'systemId' of a duct or piping system, or start from an 'elementId' (cable trays and conduits).");
            }

            // MEPSystem.Elements holds the terminals only: the ducts, pipes and fittings come from the network, plus the base equipment.
            allowed = [];
            foreach (Element member in MepSupport.MembersOf(system))
            {
                if (MepSupport.ManagerOf(member) is not null)
                {
                    seeds.Add(member);
                    _ = allowed.Add(RevitElements.ToInt64(member.Id));
                }
            }
        }
        else
        {
            seeds.Add(MepSupport.RequireMep(document, request.ElementId!.Value, "elementId"));
        }

        Transform toProject = AnalysisSupport.InternalToProject(document);
        var visited = new Dictionary<long, Element>();
        var neighbours = new Dictionary<long, SortedSet<long>>();
        var queue = new Queue<Element>();
        bool truncated = false;
        foreach (Element seed in seeds)
        {
            long id = RevitElements.ToInt64(seed.Id);
            if (visited.Count >= cap)
            {
                truncated = true;
                break;
            }

            if (!visited.ContainsKey(id))
            {
                visited[id] = seed;
                neighbours[id] = [];
                queue.Enqueue(seed);
            }
        }

        var edges = new HashSet<(long, long)>();
        var openEnds = new List<MepOpenEnd>();
        int openEndCount = 0;
        var openByNode = new Dictionary<long, int>();
        while (queue.Count > 0)
        {
            Element current = queue.Dequeue();
            long currentId = RevitElements.ToInt64(current.Id);
            int open = 0;
            foreach (Connector connector in MepSupport.ConnectorsOf(current).Where(MepSupport.IsPhysical))
            {
                if (!connector.IsConnected)
                {
                    open++;
                    openEndCount++;
                    if (openEnds.Count < MaxOpenEnds)
                    {
                        openEnds.Add(new MepOpenEnd(RevitElements.ToRef(current), connector.Id, MepSupport.PositionOf(toProject, connector), MepSupport.SizeOf(connector)));
                    }

                    continue;
                }

                foreach (Connector peer in MepSupport.Peers(connector))
                {
                    Element other = peer.Owner;
                    long otherId = RevitElements.ToInt64(other.Id);
                    if (allowed is not null && !allowed.Contains(otherId))
                    {
                        continue;
                    }

                    if (!visited.ContainsKey(otherId))
                    {
                        if (visited.Count >= cap)
                        {
                            truncated = true;
                            continue;
                        }

                        visited[otherId] = other;
                        neighbours[otherId] = [];
                        queue.Enqueue(other);
                    }

                    _ = neighbours[currentId].Add(otherId);
                    _ = neighbours[otherId].Add(currentId);
                    _ = edges.Add((Math.Min(currentId, otherId), Math.Max(currentId, otherId)));
                }
            }

            openByNode[currentId] = open;
        }

        List<long> order = visited.Keys.OrderBy(k => k).ToList();
        double totalLength = 0;
        var bySize = new Dictionary<string, (int Count, double Length)>(StringComparer.Ordinal);
        foreach (Element element in visited.Values)
        {
            if (MepSupport.LengthMetres(element) is not { } length)
            {
                continue;
            }

            totalLength += length;
            string size = MepSupport.SizeOf(element) ?? "unknown";
            bySize.TryGetValue(size, out (int Count, double Length) current);
            bySize[size] = (current.Count + 1, current.Length + length);
        }

        Page<MepNode> page = Paginator.Paginate(order, window, id =>
        {
            Element element = visited[id];
            return new MepNode(
                RevitElements.ToRef(element),
                MepSupport.CategoryOf(element),
                MepSupport.RoleOf(element),
                MepSupport.SizeOf(element),
                MepSupport.LengthMetres(element),
                openByNode.TryGetValue(id, out int open) ? open : 0,
                neighbours[id].ToList());
        });

        if (openEndCount > openEnds.Count)
        {
            toolCall.Warn(
                "open_ends_truncated",
                "Only the first " + openEnds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " of " + openEndCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " open ends are listed ('openEndCount' is the full count); use find_mep_issues to page through all of them.");
        }

        return new AnalyzeMepNetworkResult(
            page.Items,
            page.TotalCount,
            page.NextCursor,
            edges.Count,
            openEndCount,
            openEnds,
            Math.Round(totalLength, 3),
            bySize.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => new MepSizeTotal(s.Key, s.Value.Count, Math.Round(s.Value.Length, 3))).ToList(),
            truncated);
    }
}
