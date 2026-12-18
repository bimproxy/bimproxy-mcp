// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Parameters;

namespace BIMproxy.Revit.Query;

/// <summary>
/// Translates a pure <see cref="ValidatedElementQuery"/> into a Revit <see cref="FilteredElementCollector"/> pipeline: quick
/// filters first, then <see cref="ParameterFilterRuleFactory"/> rules where possible, then in-memory filters on the reduced
/// candidate set, ordered by ascending 64-bit ElementId under a 2-second main-thread time budget.
/// </summary>
public sealed class ElementQueryExecutor
{
    private readonly CategoryCatalog _categories;
    private readonly ParameterCatalog _parameters;
    private readonly QueryElementProjector _projector;
    private readonly TimeSpan _budget;
    private readonly SortedIdCache _sortedIds = new();

    /// <summary>Initializes a new instance with the default 2-second scan budget.</summary>
    public ElementQueryExecutor(
        CategoryCatalog categories,
        ParameterCatalog parameters,
        ParameterReader parameterReader,
        ModelTextFactory text)
        : this(categories, parameters, parameterReader, text, TimeSpan.FromSeconds(QueryElementsTool.BudgetSeconds))
    {
    }

    internal ElementQueryExecutor(
        CategoryCatalog categories,
        ParameterCatalog parameters,
        ParameterReader parameterReader,
        ModelTextFactory text,
        TimeSpan budget)
    {
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        _projector = new QueryElementProjector(
            parameterReader ?? throw new ArgumentNullException(nameof(parameterReader)),
            text ?? throw new ArgumentNullException(nameof(text)));
        _budget = budget;
    }

    /// <summary>Executes <paramref name="query"/> against <paramref name="doc"/> on Revit's main thread.</summary>
    /// <param name="doc">Document of the call (the host when <paramref name="link"/> is given)</param>
    /// <param name="query">Validated query</param>
    /// <param name="cancellationToken">Cancellation</param>
    /// <param name="modelVersion">Model version (cache key), or null</param>
    /// <param name="egress">Egress filter of the call: at Protected, part and order text filters compare the aliased texts</param>
    /// <param name="link">
    /// Linked model to query instead of <paramref name="doc"/>: level and type filters are read in the link, the view and the
    /// box in the host, coordinates are returned in the host
    /// </param>
    public ElementQueryExecutionResult Execute(
        Document doc,
        ValidatedElementQuery query,
        CancellationToken cancellationToken,
        string? modelVersion = null,
        EgressFilter? egress = null,
        LinkedModel? link = null)
    {
        if (doc is null)
        {
            throw new ArgumentNullException(nameof(doc));
        }

        if (query is null)
        {
            throw new ArgumentNullException(nameof(query));
        }

        var stopwatch = Stopwatch.StartNew();
        Document source = link?.Document ?? doc;

        // Resolve all document-level references and fail fast on invalid/ambiguous names.
        List<BuiltInCategory> resolvedCategories = ResolveCategories(query.Categories);
        List<RevitElementClassMapping> classMappings = query.Classes.Select(c => ElementClassRegistry.Get(c.Name)).ToList();
        Level? level = ResolveLevel(source, query.LevelId);
        DesignOption? designOption = ResolveDesignOption(source, query.DesignOptionId);
        View? view = ResolveView(doc, query.ViewId);
        XYZ? projectBasePosition = null;
        Outline? searchOutline = null;
        Outline? hostBox = null;
        if (query.BoundingBox is { } bbox)
        {
            projectBasePosition = BasePoint.GetProjectBasePoint(doc).Position;
            searchOutline = BuildSearchOutline(bbox, projectBasePosition);
            if (link is not null)
            {
                // The box of a rotated link is wider in the link: the collector keeps a superset, the host box decides.
                hostBox = searchOutline;
                QueryElementProjector.ComputeTransformedBounds(hostBox.MinimumPoint, hostBox.MaximumPoint, link.ToHost.Inverse, out XYZ linkMin, out XYZ linkMax);
                searchOutline = new Outline(linkMin, linkMax);
            }
        }

        // Part and order text filters compare what the AI sees (aliases), never the hidden text (ADR 0016).
        EgressFilter? visible = egress is { Level: PrivacyLevel.Protected } && TextOracleGuard.HasKnownValues(egress) ? egress : null;
        var paramCatalog = new DocumentParameterCatalog(source, _parameters, resolvedCategories);
        var resolvedFilters = new List<ResolvedParameterFilter>(query.ParameterFilters.Count);
        foreach (ValidatedParameterFilter filter in query.ParameterFilters)
        {
            ResolvedQueryParameter resolvedParam = paramCatalog.ResolveOrThrow(filter.RawParameter);
            if (resolvedParam.KnownStorageKind is { } knownKind)
            {
                ParameterFilterEvaluator.ValidateForStorageType(filter, knownKind);
            }

            bool compareVisible = visible is not null
                && TextOracleGuard.Classify(filter.Op) != TextComparison.Equality
                && filter.Value.TryAsString(out _);
            resolvedFilters.Add(new ResolvedParameterFilter(filter, resolvedParam, compareVisible));
        }

        var resolvedFieldParams = new List<ResolvedQueryParameter>(query.Fields.ParameterQueries.Count);
        var seenFieldParamIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawFieldParam in query.Fields.ParameterQueries)
        {
            ResolvedQueryParameter resolvedParam = paramCatalog.ResolveOrThrow(rawFieldParam, includeBuiltInFieldHints: true);
            if (seenFieldParamIds.Add(resolvedParam.CanonicalId))
            {
                resolvedFieldParams.Add(resolvedParam);
            }
        }

        // Pre-resolve familyName / typeName via one quick ElementType pass (avoids N+1 GetElement(typeId) calls).
        HashSet<long>? matchingTypeIds = null;
        if (query.FamilyName is not null || query.TypeName is not null)
        {
            matchingTypeIds = CollectMatchingTypeIds(source, query.FamilyName, query.TypeName);
            if (matchingTypeIds.Count == 0)
            {
                return new ElementQueryExecutionResult(
                    new QueryElementsResult(Array.Empty<QueryElementItem>(), 0, NextCursor: null),
                    PartialScan: false);
            }
        }

        // The sorted ids of a page-after-page walk are computed once. Not for a link: the version of the host does not change
        // when the link is reloaded.
        string? cacheKey = modelVersion is null || link is not null ? null : SortedIdCache.KeyOf(modelVersion, query) + (visible is null ? string.Empty : "|visible");
        var inMemoryParamFilters = new List<ResolvedParameterFilter>();
        List<long>? sortedIds = null;
        if (cacheKey is not null && _sortedIds.TryGet(cacheKey, out SortedIdEntry? cachedEntry))
        {
            sortedIds = cachedEntry.Ids;
            inMemoryParamFilters = cachedEntry.InMemoryFilters;
        }

        if (sortedIds is null)
        {
            sortedIds = CollectSortedIds(doc, link, query, resolvedCategories, classMappings, level, designOption, view, searchOutline, resolvedFilters, inMemoryParamFilters, cancellationToken);
            if (sortedIds.Count == 0)
            {
                return new ElementQueryExecutionResult(
                    new QueryElementsResult(Array.Empty<QueryElementItem>(), 0, NextCursor: null),
                    PartialScan: false);
            }

            if (cacheKey is not null)
            {
                _sortedIds.Add(cacheKey, new SortedIdEntry(modelVersion!, sortedIds, inMemoryParamFilters));
            }
        }

        // Time-sliced keyset scan with lazy field projection.
        bool requiresClassSubtypeCheck = classMappings.Any(m => m.RequiresRuntimeSubtypeCheck);
        bool hasInMemoryFilter = requiresClassSubtypeCheck || matchingTypeIds is not null || inMemoryParamFilters.Count > 0 || hostBox is not null;
        bool needsProjectBase = query.Fields.IncludeBoundingBox || query.Fields.IncludeLocation;

        var typeCache = new Dictionary<long, QueryTypeInfo>();
        var levelCache = new Dictionary<long, QueryLevelInfo>();
        var categoryCache = new Dictionary<long, CategoryRef>();
        QueryScanResult<QueryElementItem> scan = QueryPageScanner.Scan(
            sortedIds,
            query.Page,
            hasInMemoryFilter,
            () => stopwatch.Elapsed,
            _budget,
            candidateId =>
            {
                Element? element = source.GetElement(new ElementId(candidateId));
                if (element is null)
                {
                    return null;
                }

                if (hostBox is not null && !IsInHostBox(element, link, hostBox, query.BoundingBox!.Mode))
                {
                    return null;
                }

                if (requiresClassSubtypeCheck && !MatchesAnyClass(element, classMappings))
                {
                    return null;
                }

                if (matchingTypeIds is not null)
                {
                    long effectiveTypeId = element is ElementType
                        ? candidateId
                        : RevitElements.ToInt64(element.GetTypeId());
                    if (!matchingTypeIds.Contains(effectiveTypeId))
                    {
                        return null;
                    }
                }

                if (inMemoryParamFilters.Count > 0 && !QueryParameterFilters.MatchesInMemoryParameters(source, element, inMemoryParamFilters, visible))
                {
                    return null;
                }

                if (needsProjectBase)
                {
                    projectBasePosition ??= BasePoint.GetProjectBasePoint(doc).Position;
                }

                return _projector.Project(source, element, link is null ? view : null, projectBasePosition, query, resolvedFieldParams, typeCache, levelCache, categoryCache, link);
            },
            cancellationToken);

        return new ElementQueryExecutionResult(
            new QueryElementsResult(
                scan.Items,
                scan.TotalCount,
                scan.NextCursor,
                query.Fields.IncludeType ? PageDictionary(scan.Items, i => i.TypeId, typeCache) : null,
                query.Fields.IncludeLevel ? PageDictionary(scan.Items, i => i.LevelId, levelCache) : null,
                query.Fields.IncludeCategory ? PageDictionary(scan.Items, i => i.CategoryId, categoryCache) : null),
            scan.PartialScan);
    }

    private static List<long> CollectSortedIds(
        Document doc,
        LinkedModel? link,
        ValidatedElementQuery query,
        List<BuiltInCategory> resolvedCategories,
        List<RevitElementClassMapping> classMappings,
        Level? level,
        DesignOption? designOption,
        View? view,
        Outline? searchOutline,
        List<ResolvedParameterFilter> resolvedFilters,
        List<ResolvedParameterFilter> inMemoryParamFilters,
        CancellationToken cancellationToken)
    {
        var deferredFilters = new List<ResolvedParameterFilter>();
        ICollection<ElementId> candidateIds;
        Document source = link?.Document ?? doc;
        using (FilteredElementCollector collector = CreateBaseCollector(doc, view, link))
        {
            bool hasFilter = ApplyQuickFilters(collector, query.IncludeTypes, resolvedCategories, classMappings, level, query.BoundingBox, searchOutline, supersetOnly: link is not null);
            if (designOption is not null)
            {
                collector.WherePasses(new ElementDesignOptionFilter(designOption.Id));
                hasFilter = true;
            }

            if (query.WorksetId is { } worksetId)
            {
                if (!source.IsWorkshared)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "The document is not workshared: 'worksetId' does not apply.", "Omit 'worksetId'.");
                }

                collector.WherePasses(new ElementWorksetFilter(new WorksetId(worksetId)));
                hasFilter = true;
            }

            if (query.PhaseId is { } phaseId)
            {
                if (source.GetElement(new ElementId(phaseId)) is not Phase)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'phaseId' is not a phase of this document.", "Call list_phases for the phase ids.");
                }

                ElementOnPhaseStatus status = query.PhaseStatus switch
                {
                    "existing" => ElementOnPhaseStatus.Existing,
                    "demolished" => ElementOnPhaseStatus.Demolished,
                    "temporary" => ElementOnPhaseStatus.Temporary,
                    _ => ElementOnPhaseStatus.New,
                };
                collector.WherePasses(new ElementPhaseStatusFilter(new ElementId(phaseId), status));
                hasFilter = true;
            }

            foreach (ResolvedParameterFilter rf in resolvedFilters)
            {
                if (QueryParameterFilters.TryBuildRuleDirectly(source, rf, out FilterRule? rule))
                {
                    collector.WherePasses(new ElementParameterFilter(rule!));
                    hasFilter = true;
                }
                else
                {
                    deferredFilters.Add(rf);
                }
            }

            if (!hasFilter)
            {
                // Revit throws if ToElementIds() is called on a collector with no filter.
                collector.WherePasses(new LogicalOrFilter(
                    new ElementIsElementTypeFilter(inverted: false),
                    new ElementIsElementTypeFilter(inverted: true)));
            }

            candidateIds = collector.ToElementIds();
        }

        if (candidateIds.Count == 0)
        {
            return [];
        }

        // For deferred parameter filters (typically BuiltInParameter doubles needing SpecTypeId probe)
        foreach (ResolvedParameterFilter deferred in deferredFilters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (QueryParameterFilters.TryProbeAndPushDown(source, ref candidateIds, deferred))
            {
                if (candidateIds.Count == 0)
                {
                    return [];
                }
            }
            else
            {
                inMemoryParamFilters.Add(deferred);
            }
        }

        // Sort candidate 64-bit ids ascending for deterministic keyset pagination.
        var sortedIds = new List<long>(candidateIds.Count);
        foreach (ElementId id in candidateIds)
        {
            sortedIds.Add(RevitElements.ToInt64(id));
        }

        sortedIds.Sort();

        return sortedIds;
    }

    private static Dictionary<string, T> PageDictionary<T>(
        IReadOnlyList<QueryElementItem> items,
        Func<QueryElementItem, long?> idOf,
        Dictionary<long, T> cache)
    {
        var page = new Dictionary<string, T>();
        foreach (QueryElementItem item in items)
        {
            if (idOf(item) is { } id && cache.TryGetValue(id, out T? info))
            {
                page[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = info;
            }
        }

        return page;
    }

    private List<BuiltInCategory> ResolveCategories(IReadOnlyList<string> rawCategories)
    {
        var result = new List<BuiltInCategory>(rawCategories.Count);
        var seen = new HashSet<BuiltInCategory>();
        for (int i = 0; i < rawCategories.Count; i++)
        {
            BuiltInCategory category = _categories.ResolveOrThrow(rawCategories[i]);
            if (seen.Add(category))
            {
                result.Add(category);
            }
        }

        return result;
    }

    private static Level? ResolveLevel(Document doc, long? levelId)
    {
        if (!levelId.HasValue)
        {
            return null;
        }

        if (doc.GetElement(new ElementId(levelId.Value)) is Level level)
        {
            return level;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "No Level with the supplied 'levelId' exists in the target document.",
            "Call 'list_levels' to obtain a valid Level id and retry.",
            ErrorDetails.Technical(("levelId", levelId.Value.ToString(CultureInfo.InvariantCulture))));
    }

    private static DesignOption? ResolveDesignOption(Document doc, long? designOptionId)
    {
        if (!designOptionId.HasValue)
        {
            return null;
        }

        if (doc.GetElement(new ElementId(designOptionId.Value)) is DesignOption option)
        {
            return option;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "No design option with the supplied 'designOptionId' exists in the target document.",
            "Call 'list_phases' with 'includeDesignOptions': true to obtain a design option id, or omit 'designOptionId'.",
            ErrorDetails.Technical(("designOptionId", designOptionId.Value.ToString(CultureInfo.InvariantCulture))));
    }

    private static View? ResolveView(Document doc, long? viewId)
    {
        if (!viewId.HasValue)
        {
            return null;
        }

        Element? element = doc.GetElement(new ElementId(viewId.Value));
        if (element is not View view)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No View with the supplied 'viewId' exists in the target document.",
                "Call 'list_views' to obtain a valid graphical View id and retry.",
                ErrorDetails.Technical(("viewId", viewId.Value.ToString(CultureInfo.InvariantCulture))));
        }

        if (view.IsTemplate)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A view template cannot be used as 'viewId'.",
                "Call 'list_views' (with 'includeTemplates': false) to obtain a non-template graphical View id.",
                ErrorDetails.Technical(("viewId", viewId.Value.ToString(CultureInfo.InvariantCulture))));
        }

        return view;
    }

    private static Outline BuildSearchOutline(ValidatedBoundingBox box, XYZ projectBasePosition)
    {
        var min = new XYZ(
            projectBasePosition.X + UnitUtils.ConvertToInternalUnits(box.MinX, UnitTypeId.Meters),
            projectBasePosition.Y + UnitUtils.ConvertToInternalUnits(box.MinY, UnitTypeId.Meters),
            projectBasePosition.Z + UnitUtils.ConvertToInternalUnits(box.MinZ, UnitTypeId.Meters));
        var max = new XYZ(
            projectBasePosition.X + UnitUtils.ConvertToInternalUnits(box.MaxX, UnitTypeId.Meters),
            projectBasePosition.Y + UnitUtils.ConvertToInternalUnits(box.MaxY, UnitTypeId.Meters),
            projectBasePosition.Z + UnitUtils.ConvertToInternalUnits(box.MaxZ, UnitTypeId.Meters));

        var outline = new Outline(min, max);
        if (outline.IsEmpty)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'boundingBox' defines an empty Revit Outline.",
                "Provide a non-empty 3D bounding box where 'min' is less than 'max' in metres (project coordinates).");
        }

        return outline;
    }

    private static HashSet<long> CollectMatchingTypeIds(Document doc, string? familyName, string? typeName)
    {
        var matching = new HashSet<long>();
        using var collector = new FilteredElementCollector(doc);
        foreach (Element element in collector.OfClass(typeof(ElementType)))
        {
            if (element is not ElementType elementType)
            {
                continue;
            }

            if (familyName is not null
                && !string.Equals(elementType.FamilyName, familyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (typeName is not null
                && !string.Equals(elementType.Name, typeName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matching.Add(RevitElements.ToInt64(elementType.Id));
        }

        return matching;
    }

    private static FilteredElementCollector CreateBaseCollector(Document doc, View? view, LinkedModel? link)
    {
        if (view is null)
        {
            return new FilteredElementCollector(link?.Document ?? doc);
        }

        try
        {
            // The elements of a link that the host view shows (Revit 2024 and later).
            return link is null
                ? new FilteredElementCollector(doc, view.Id)
                : new FilteredElementCollector(doc, view.Id, link.Instance.Id);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The supplied 'viewId' does not support graphical element iteration (for example a schedule or browser view).",
                "Choose a graphical view such as a FloorPlan, CeilingPlan, Section, Elevation, or ThreeD view from 'list_views'.",
                ErrorDetails.Technical(("viewId", RevitElements.ToInt64(view.Id).ToString(CultureInfo.InvariantCulture))));
        }
    }

    private static bool ApplyQuickFilters(
        FilteredElementCollector collector,
        bool includeTypes,
        List<BuiltInCategory> categories,
        List<RevitElementClassMapping> classMappings,
        Level? level,
        ValidatedBoundingBox? bbox,
        Outline? searchOutline,
        bool supersetOnly)
    {
        bool hasFilter = false;

        if (!includeTypes)
        {
            collector.WhereElementIsNotElementType();
            hasFilter = true;
        }

        if (categories.Count == 1)
        {
            collector.WherePasses(new ElementCategoryFilter(categories[0]));
            hasFilter = true;
        }
        else if (categories.Count > 1)
        {
            collector.WherePasses(new ElementMulticategoryFilter(categories));
            hasFilter = true;
        }

        if (classMappings.Count > 0)
        {
            List<Type> quickTypes = classMappings.Select(m => m.QuickFilterType).Distinct().ToList();
            if (quickTypes.Count == 1)
            {
                collector.WherePasses(new ElementClassFilter(quickTypes[0]));
            }
            else
            {
                collector.WherePasses(new ElementMulticlassFilter(quickTypes));
            }

            hasFilter = true;
        }

        if (level is not null)
        {
            collector.WherePasses(new ElementLevelFilter(level.Id));
            hasFilter = true;
        }

        if (bbox is not null && searchOutline is not null)
        {
            ElementFilter boxFilter = bbox.Mode == QueryBoundingBoxMode.Inside && !supersetOnly
                ? new BoundingBoxIsInsideFilter(searchOutline)
                : new BoundingBoxIntersectsFilter(searchOutline);
            collector.WherePasses(boxFilter);
            hasFilter = true;
        }

        return hasFilter;
    }

    private static bool IsInHostBox(Element element, LinkedModel? link, Outline hostBox, QueryBoundingBoxMode mode)
    {
        if (!QueryElementProjector.TryGetHostBounds(element, null, link, out XYZ min, out XYZ max))
        {
            return false;
        }

        var bounds = new Outline(min, max);
        return mode == QueryBoundingBoxMode.Inside
            ? hostBox.ContainsOtherOutline(bounds, 0)
            : hostBox.Intersects(bounds, 0);
    }

    private static bool MatchesAnyClass(Element element, List<RevitElementClassMapping> mappings)
    {
        for (int i = 0; i < mappings.Count; i++)
        {
            if (mappings[i].TargetType.IsInstanceOfType(element))
            {
                return true;
            }
        }

        return false;
    }
}
