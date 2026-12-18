// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>
/// Handler for <c>find_clashes</c> (analysis, Read): solid intersections between two sets of elements, each in the host model or
/// in a linked model; the geometry of a link is moved into host coordinates before it is compared.
/// </summary>
public sealed class FindClashesHandler : RevitToolHandler<FindClashesRequest, FindClashesResult>
{
    private const int ProgressStep = 25;

    /// <summary>Maximum number of solid pairs intersected for one pair of elements.</summary>
    private const int MaxSolidPairs = 64;

    /// <summary>Maximum number of elements whose solids are kept in memory at once.</summary>
    private const int MaxCachedElements = 300;

    /// <summary>Wall-clock budget of one call: the clashes found so far are returned when it is spent.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    public FindClashesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnalysisTools.FindClashes;

    /// <inheritdoc />
    protected override JsonTypeInfo<FindClashesRequest> RequestTypeInfo => ContractsJsonContext.Default.FindClashesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<FindClashesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseFindClashesResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override FindClashesResult Execute(ToolCall<FindClashesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        FindClashesRequest request = toolCall.Request;
        double toleranceFeet = AnalysisSupport.Feet(AnalysisRules.ValidateTolerance(request.Tolerance));
        double minVolume = toleranceFeet * toleranceFeet * toleranceFeet;

        LinkedModel? linkA = LinkedModel.ResolveOptional(document, request.A?.LinkInstanceId);
        LinkedModel? linkB = request.B is null ? linkA : LinkedModel.ResolveOptional(document, request.B.LinkInstanceId);
        List<Element> setA = AnalysisSupport.ResolveSelection(linkA?.Document ?? document, request.A, "a", _categories, AnalysisLimits.MaxClashElementsPerSide);
        List<Element>? setB = request.B is null
            ? null
            : AnalysisSupport.ResolveSelection(linkB?.Document ?? document, request.B, "b", _categories, AnalysisLimits.MaxClashElementsPerSide);

        // Two sides read through different instances (host and link, or two links) hold different elements under equal ids.
        bool separate = linkA?.InstanceId != linkB?.InstanceId;
        var elementsA = new Dictionary<long, Element>();
        Dictionary<long, Element> elementsB = separate ? new Dictionary<long, Element>() : elementsA;
        List<AnalysisBox> boxesA = Boxes(setA, elementsA, linkA);
        List<AnalysisBox>? boxesB = setB is null ? null : Boxes(setB, elementsB, linkB);
        if (boxesA.Count < setA.Count || (setB is not null && boxesB!.Count < setB.Count))
        {
            toolCall.Warn("elements_without_geometry", "Some elements have no bounding box (no geometry) and were ignored.");
        }

        IReadOnlyList<IdPair> candidates = AnalysisRules.FindCandidatePairs(boxesA, boxesB, AnalysisLimits.MaxClashCandidatePairs, out bool truncated, separate);
        if (truncated)
        {
            toolCall.Warn("work_capped", "More than " + AnalysisLimits.MaxClashCandidatePairs + " pairs overlap: only the first were tested. Narrow the sets.");
        }

        Transform internalToProject = AnalysisSupport.InternalToProject(document);
        using Options options = AnalysisSupport.CreateOptions();
        var solidsById = new SolidCache(MaxCachedElements);
        var clashes = new List<(Element A, Element B, double Volume, XYZ Point)>();
        int tested = 0;
        int failures = 0;
        int cappedPairs = 0;
        bool outOfTime = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < candidates.Count; i++)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            if (clock.Elapsed > Budget)
            {
                outOfTime = true;
                break;
            }

            if (i % ProgressStep == 0)
            {
                toolCall.ReportProgress(i, candidates.Count);
            }

            Element a = elementsA[candidates[i].First];
            Element b = elementsB[candidates[i].Second];
            if (!separate && IsIgnoredPair(a.Document, a, b))
            {
                continue;
            }

            tested++;
            (double volume, XYZ? point, bool failed, bool capped) = Intersect(Solids(solidsById, a, options, linkA), Solids(solidsById, b, options, linkB), toolCall.CancellationToken);
            if (failed)
            {
                failures++;
            }

            if (capped)
            {
                cappedPairs++;
            }

            if (point is not null && volume > minVolume)
            {
                clashes.Add((a, b, volume, point));
            }
        }

        toolCall.ReportProgress(candidates.Count, candidates.Count);
        if (outOfTime)
        {
            truncated = true;
            toolCall.Warn(
                "work_capped",
                "The time budget of " + (int)Budget.TotalSeconds + " s was spent after " + tested + " of " + candidates.Count + " candidate pairs: the clashes found so far are returned. Narrow the sets or add a category filter.");
        }

        if (cappedPairs > 0)
        {
            toolCall.Warn("work_capped", cappedPairs + " element pairs have more than " + MaxSolidPairs + " solid pairs: only the first were intersected, their clash volume may be incomplete.");
        }

        if (failures > 0)
        {
            toolCall.Warn("solid_operation_failed", failures + " pairs could not be intersected by Revit and were skipped.");
        }

        List<(Element A, Element B, double Volume, XYZ Point)> ordered = clashes
            .OrderBy(c => RevitElements.ToInt64(c.A.Id))
            .ThenBy(c => RevitElements.ToInt64(c.B.Id))
            .ToList();
        Page<ClashPair> page = Paginator.Paginate(ordered, window, c => new ClashPair(
            RevitElements.ToRef(c.A),
            RevitElements.ToRef(c.B),
            CategoryText(c.A),
            CategoryText(c.B),
            AnalysisSupport.CubicMetres(c.Volume),
            AnalysisSupport.ToProject(internalToProject, c.Point),
            linkA?.InstanceId,
            linkB?.InstanceId));
        return new FindClashesResult(
            page.Items,
            page.TotalCount,
            page.NextCursor,
            boxesA.Count,
            (boxesB ?? boxesA).Count,
            tested,
            truncated);
    }

    private static List<AnalysisBox> Boxes(List<Element> set, Dictionary<long, Element> elements, LinkedModel? link)
    {
        var boxes = new List<AnalysisBox>(set.Count);
        foreach (Element element in set)
        {
            if (AnalysisSupport.GetBox(element, link?.ToHost) is { } box)
            {
                boxes.Add(box);
                elements[box.Id] = element;
            }
        }

        return boxes;
    }

    // Solids in host coordinates, cached per link instance and id.
    private static List<Solid> Solids(SolidCache cache, Element element, Options options, LinkedModel? link)
    {
        var key = (link?.InstanceId ?? 0, RevitElements.ToInt64(element.Id));
        if (!cache.TryGet(key, out List<Solid>? solids))
        {
            solids = AnalysisSupport.GetSolids(element, options);
            if (link is not null)
            {
                solids = solids.ConvertAll(solid => SolidUtils.CreateTransformed(solid, link.ToHost));
            }

            cache.Add(key, solids);
        }

        return solids;
    }

    private static bool IsIgnoredPair(Document document, Element a, Element b)
    {
        if (IsHostedBy(a, b) || IsHostedBy(b, a))
        {
            return true;
        }

        if (a is FamilyInstance fa && b is FamilyInstance fb && fa.SuperComponent is { } sa && fb.SuperComponent is { } sb && sa.Id == sb.Id)
        {
            return true;
        }

        try
        {
            return JoinGeometryUtils.AreElementsJoined(document, a, b);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // An element that cannot be joined (for example a family without joinable geometry) is not joined.
            return false;
        }
    }

    private static bool IsHostedBy(Element child, Element host) =>
        child is FamilyInstance instance && (instance.Host?.Id == host.Id || instance.SuperComponent?.Id == host.Id);

    private static (double Volume, XYZ? Point, bool Failed, bool Capped) Intersect(List<Solid> first, List<Solid> second, System.Threading.CancellationToken cancellationToken)
    {
        int solidPairs = 0;
        bool capped = false;
        double total = 0;
        double x = 0;
        double y = 0;
        double z = 0;
        bool failed = false;
        foreach (Solid a in first)
        {
            foreach (Solid b in second)
            {
                if (solidPairs >= MaxSolidPairs)
                {
                    capped = true;
                    break;
                }

                solidPairs++;
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Solid? common = BooleanOperationsUtils.ExecuteBooleanOperation(a, b, BooleanOperationsType.Intersect);
                    if (common is null || common.Faces.Size == 0)
                    {
                        continue;
                    }

                    double volume = common.Volume;
                    if (volume <= 0)
                    {
                        continue;
                    }

                    XYZ c = common.ComputeCentroid();
                    total += volume;
                    x += c.X * volume;
                    y += c.Y * volume;
                    z += c.Z * volume;
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException)
                {
                    // Revit cannot intersect these two solids (degenerate or tangent geometry)
                    failed = true;
                }
            }
        }

        return total > 0 ? (total, new XYZ(x / total, y / total, z / total), failed, capped) : (0, null, failed, capped);
    }

    private BIMproxy.Contracts.Model.ModelText CategoryText(Element element) => _text.Create(element.Category?.Name, DataClass.Technical);

    /// <summary>Bounded least-recently-used cache of element solids: the oldest entry leaves first.</summary>
    private sealed class SolidCache
    {
        private readonly int _capacity;
        private readonly Dictionary<(long Link, long Id), LinkedListNode<((long Link, long Id) Key, List<Solid> Solids)>> _nodes = new();
        private readonly LinkedList<((long Link, long Id) Key, List<Solid> Solids)> _order = new();

        public SolidCache(int capacity) => _capacity = capacity;

        public bool TryGet((long Link, long Id) key, out List<Solid> solids)
        {
            if (_nodes.TryGetValue(key, out LinkedListNode<((long Link, long Id) Key, List<Solid> Solids)>? node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                solids = node.Value.Solids;
                return true;
            }

            solids = null!;
            return false;
        }

        public void Add((long Link, long Id) key, List<Solid> solids)
        {
            if (_nodes.Count >= _capacity && _order.Last is { } oldest)
            {
                _order.RemoveLast();
                _nodes.Remove(oldest.Value.Key);
            }

            _nodes[key] = _order.AddFirst((key, solids));
        }
    }
}
