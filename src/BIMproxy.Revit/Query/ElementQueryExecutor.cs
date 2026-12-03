// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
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
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Parameters;
using ContractModelText = BIMproxy.Contracts.Model.ModelText;
using ContractParameterValue = BIMproxy.Contracts.Model.ParameterValue;

namespace BIMproxy.Revit.Query;

/// <summary>Outcome of executing a validated element query in Revit.</summary>
/// <param name="Result">Contract result page.</param>
/// <param name="PartialScan">True when the main-thread scan budget was reached before finishing.</param>
public sealed record ElementQueryExecutionResult(
    QueryElementsResult Result,
    bool PartialScan);

/// <summary>
/// Translates a pure <see cref="ValidatedElementQuery"/> into a Revit <see cref="FilteredElementCollector"/> pipeline:
/// quick filters first, then <see cref="ParameterFilterRuleFactory"/> rules where possible, then in-memory filters on
/// the reduced candidate set, ordered by ascending 64-bit ElementId under a 2-second main-thread time budget.
/// </summary>
public sealed class ElementQueryExecutor
{
    private readonly CategoryCatalog _categories;
    private readonly ParameterCatalog _parameters;
    private readonly ParameterReader _parameterReader;
    private readonly ModelTextFactory _text;
    private readonly TimeSpan _budget;
    private readonly SortedIdCache _sortedIds = new();

    /// <summary>Initializes a new instance with the default 2-second scan budget.</summary>
    /// <param name="categories">Language-independent category catalog.</param>
    /// <param name="parameters">Language-independent built-in parameter catalog.</param>
    /// <param name="parameterReader">Typed parameter value reader.</param>
    /// <param name="text">Model text factory.</param>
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
        _parameterReader = parameterReader ?? throw new ArgumentNullException(nameof(parameterReader));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _budget = budget;
    }

    /// <summary>Executes <paramref name="query"/> against <paramref name="doc"/> on Revit's main thread.</summary>
    /// <param name="doc">Target Revit document.</param>
    /// <param name="query">Validated pure query specification.</param>
    /// <param name="cancellationToken">Cancellation token observed between candidates.</param>
    /// <param name="modelVersion">Current model version token of the document; when given, the sorted candidate ids of a query are reused by the next pages while the model does not change.</param>
    /// <returns>The execution result page and partial-scan flag.</returns>
    public ElementQueryExecutionResult Execute(
        Document doc,
        ValidatedElementQuery query,
        CancellationToken cancellationToken,
        string? modelVersion = null)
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

        // 1. Resolve all document-level references and fail fast on invalid/ambiguous names.
        List<BuiltInCategory> resolvedCategories = ResolveCategories(query.Categories);
        List<RevitElementClassMapping> classMappings = query.Classes.Select(c => ElementClassRegistry.Get(c.Name)).ToList();
        Level? level = ResolveLevel(doc, query.LevelId);
        View? view = ResolveView(doc, query.ViewId);
        XYZ? projectBasePosition = null;
        Outline? searchOutline = null;
        if (query.BoundingBox is { } bbox)
        {
            projectBasePosition = BasePoint.GetProjectBasePoint(doc).Position;
            searchOutline = BuildSearchOutline(bbox, projectBasePosition);
        }

        var paramCatalog = new DocumentParameterCatalog(doc, _parameters, resolvedCategories);
        var resolvedFilters = new List<ResolvedParameterFilter>(query.ParameterFilters.Count);
        foreach (ValidatedParameterFilter filter in query.ParameterFilters)
        {
            ResolvedQueryParameter resolvedParam = paramCatalog.ResolveOrThrow(filter.RawParameter);
            if (resolvedParam.KnownStorageKind is { } knownKind)
            {
                ParameterFilterEvaluator.ValidateForStorageType(filter, knownKind);
            }

            resolvedFilters.Add(new ResolvedParameterFilter(filter, resolvedParam));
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

        // 2. Pre-resolve familyName / typeName via one quick ElementType pass (avoids N+1 GetElement(typeId) calls).
        HashSet<long>? matchingTypeIds = null;
        if (query.FamilyName is not null || query.TypeName is not null)
        {
            matchingTypeIds = CollectMatchingTypeIds(doc, query.FamilyName, query.TypeName);
            if (matchingTypeIds.Count == 0)
            {
                return new ElementQueryExecutionResult(
                    new QueryElementsResult(Array.Empty<QueryElementItem>(), 0, NextCursor: null),
                    PartialScan: false);
            }
        }

        // The sorted ids of a page-after-page walk are computed once: same query and same model version give the same ids.
        string? cacheKey = modelVersion is null ? null : SortedIdCache.KeyOf(modelVersion, query);
        var inMemoryParamFilters = new List<ResolvedParameterFilter>();
        List<long>? sortedIds = null;
        if (cacheKey is not null && _sortedIds.TryGet(cacheKey, out SortedIdEntry? cachedEntry))
        {
            sortedIds = cachedEntry.Ids;
            inMemoryParamFilters = cachedEntry.InMemoryFilters;
        }

        if (sortedIds is null)
        {
            sortedIds = CollectSortedIds(doc, query, resolvedCategories, classMappings, level, view, searchOutline, resolvedFilters, inMemoryParamFilters, cancellationToken);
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

        // 6. Time-sliced keyset scan with lazy field projection.
        bool requiresClassSubtypeCheck = classMappings.Any(m => m.RequiresRuntimeSubtypeCheck);
        bool hasInMemoryFilter = requiresClassSubtypeCheck || matchingTypeIds is not null || inMemoryParamFilters.Count > 0;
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
                Element? element = doc.GetElement(new ElementId(candidateId));
                if (element is null)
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

                if (inMemoryParamFilters.Count > 0 && !MatchesInMemoryParameters(doc, element, inMemoryParamFilters))
                {
                    return null;
                }

                if (needsProjectBase)
                {
                    projectBasePosition ??= BasePoint.GetProjectBasePoint(doc).Position;
                }

                return ProjectElement(doc, element, view, projectBasePosition, query, resolvedFieldParams, typeCache, levelCache, categoryCache);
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
        ValidatedElementQuery query,
        List<BuiltInCategory> resolvedCategories,
        List<RevitElementClassMapping> classMappings,
        Level? level,
        View? view,
        Outline? searchOutline,
        List<ResolvedParameterFilter> resolvedFilters,
        List<ResolvedParameterFilter> inMemoryParamFilters,
        CancellationToken cancellationToken)
    {
        // 3. Build FilteredElementCollector with QUICK filters first, then directly pushable ParameterFilterRuleFactory rules.
        var deferredFilters = new List<ResolvedParameterFilter>();
        ICollection<ElementId> candidateIds;
        using (FilteredElementCollector collector = CreateBaseCollector(doc, view))
        {
            bool hasFilter = ApplyQuickFilters(collector, query.IncludeTypes, resolvedCategories, classMappings, level, query.BoundingBox, searchOutline);

            foreach (ResolvedParameterFilter rf in resolvedFilters)
            {
                if (TryBuildRuleDirectly(doc, rf, out FilterRule? rule))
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
                // Revit throws if ToElementIds() is called on a collector with no filter (e.g. includeTypes: true with no other filters).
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

        // 4. For deferred parameter filters (typically BuiltInParameter doubles needing SpecTypeId probe),
        //    probe one element to discover storage type & SI unit, then push down via ParameterFilterRuleFactory where possible.
        foreach (ResolvedParameterFilter deferred in deferredFilters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryProbeAndPushDown(doc, ref candidateIds, deferred))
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

        // 5. Sort candidate 64-bit ids ascending for deterministic keyset pagination.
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

    private static FilteredElementCollector CreateBaseCollector(Document doc, View? view)
    {
        if (view is null)
        {
            return new FilteredElementCollector(doc);
        }

        try
        {
            return new FilteredElementCollector(doc, view.Id);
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
        Outline? searchOutline)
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
            ElementFilter boxFilter = bbox.Mode == QueryBoundingBoxMode.Inside
                ? new BoundingBoxIsInsideFilter(searchOutline)
                : new BoundingBoxIntersectsFilter(searchOutline);
            collector.WherePasses(boxFilter);
            hasFilter = true;
        }

        return hasFilter;
    }

    private static bool TryBuildRuleDirectly(Document doc, ResolvedParameterFilter rf, out FilterRule? rule)
    {
        rule = null;
        ValidatedParameterFilter filter = rf.Filter;
        ResolvedQueryParameter param = rf.Parameter;

        if (filter.Op == QueryOperator.HasValue)
        {
            rule = ParameterFilterRuleFactory.CreateHasValueParameterRule(param.ParameterId);
            return true;
        }

        if (filter.Op == QueryOperator.HasNoValue)
        {
            rule = ParameterFilterRuleFactory.CreateHasNoValueParameterRule(param.ParameterId);
            return true;
        }

        if (param.KnownStorageKind is not { } kind)
        {
            return false;
        }

        switch (kind)
        {
            case ParameterStorageKind.Text:
                return filter.Value.TryAsString(out string text)
                    && TryCreateStringRule(param.ParameterId, filter.Op, text, out rule);

            case ParameterStorageKind.WholeNumber:
                return filter.Value.TryAsInt32(out int intVal)
                    && TryCreateIntegerRule(param.ParameterId, filter.Op, intVal, out rule);

            case ParameterStorageKind.ElementId:
                return filter.Value.TryAsInt64(out long elemId)
                    && TryCreateElementIdRule(param.ParameterId, filter.Op, new ElementId(elemId), out rule);

            case ParameterStorageKind.RealNumber:
                if (param.KnownDataType is not null && filter.Value.TryAsDouble(out double siValue))
                {
                    (double internalValue, double internalTolerance) = ConvertSiToInternal(doc, param.KnownDataType, siValue);
                    return TryCreateDoubleRule(param.ParameterId, filter.Op, internalValue, internalTolerance, out rule);
                }

                return false;

            default:
                return false;
        }
    }

    private static bool TryProbeAndPushDown(
        Document doc,
        ref ICollection<ElementId> candidateIds,
        ResolvedParameterFilter rf)
    {
        Parameter? sample = ProbeSampleParameter(doc, candidateIds, rf.Parameter);
        if (sample is null)
        {
            // No candidate has this parameter: validate if storage kind was unknown, and leave for in-memory evaluation (which yields 0 matches).
            return false;
        }

        ParameterStorageKind storageKind = DocumentParameterCatalog.MapStorageType(sample.StorageType);
        ParameterFilterEvaluator.ValidateForStorageType(rf.Filter, storageKind);

        FilterRule? rule = null;
        bool built = storageKind switch
        {
            ParameterStorageKind.Text when rf.Filter.Value.TryAsString(out string text) =>
                TryCreateStringRule(rf.Parameter.ParameterId, rf.Filter.Op, text, out rule),
            ParameterStorageKind.WholeNumber when rf.Filter.Value.TryAsInt32(out int intVal) =>
                TryCreateIntegerRule(rf.Parameter.ParameterId, rf.Filter.Op, intVal, out rule),
            ParameterStorageKind.ElementId when rf.Filter.Value.TryAsInt64(out long elemId) =>
                TryCreateElementIdRule(rf.Parameter.ParameterId, rf.Filter.Op, new ElementId(elemId), out rule),
            ParameterStorageKind.RealNumber when rf.Filter.Value.TryAsDouble(out double siValue) =>
                TryCreateDoubleRuleFromSample(doc, sample, rf.Parameter.ParameterId, rf.Filter.Op, siValue, out rule),
            _ => false,
        };

        if (!built || rule is null)
        {
            return false;
        }

        using var narrowing = new FilteredElementCollector(doc, candidateIds);
        narrowing.WherePasses(new ElementParameterFilter(rule));
        candidateIds = narrowing.ToElementIds();
        return true;
    }

    private static Parameter? ProbeSampleParameter(
        Document doc,
        ICollection<ElementId> candidateIds,
        ResolvedQueryParameter parameter)
    {
        using (var probeCollector = new FilteredElementCollector(doc, candidateIds))
        {
            probeCollector.WherePasses(new ElementParameterFilter(
                ParameterFilterRuleFactory.CreateHasValueParameterRule(parameter.ParameterId)));
            Element? firstWithValue = probeCollector.FirstElement();
            if (firstWithValue is not null)
            {
                ElementType? firstType = GetElementType(doc, firstWithValue);
                Parameter? found = parameter.FindOn(firstWithValue, firstType, out _);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        // Fallback: inspect up to 16 candidates directly (covers parameters whose value is currently unset on every element).
        int inspected = 0;
        foreach (ElementId id in candidateIds)
        {
            Element? element = doc.GetElement(id);
            if (element is not null)
            {
                ElementType? elementType = GetElementType(doc, element);
                Parameter? found = parameter.FindOn(element, elementType, out _);
                if (found is not null)
                {
                    return found;
                }
            }

            inspected++;
            if (inspected >= 16)
            {
                break;
            }
        }

        return null;
    }

    private static bool TryCreateStringRule(ElementId paramId, QueryOperator op, string value, out FilterRule? rule)
    {
        rule = op switch
        {
            QueryOperator.Eq => ParameterFilterRuleFactory.CreateEqualsRule(paramId, value),
            QueryOperator.Ne => ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, value),
            QueryOperator.Lt => ParameterFilterRuleFactory.CreateLessRule(paramId, value),
            QueryOperator.Le => ParameterFilterRuleFactory.CreateLessOrEqualRule(paramId, value),
            QueryOperator.Gt => ParameterFilterRuleFactory.CreateGreaterRule(paramId, value),
            QueryOperator.Ge => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(paramId, value),
            QueryOperator.Contains => ParameterFilterRuleFactory.CreateContainsRule(paramId, value),
            QueryOperator.StartsWith => ParameterFilterRuleFactory.CreateBeginsWithRule(paramId, value),
            _ => null,
        };
        return rule is not null;
    }

    private static bool TryCreateIntegerRule(ElementId paramId, QueryOperator op, int value, out FilterRule? rule)
    {
        rule = op switch
        {
            QueryOperator.Eq => ParameterFilterRuleFactory.CreateEqualsRule(paramId, value),
            QueryOperator.Ne => ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, value),
            QueryOperator.Lt => ParameterFilterRuleFactory.CreateLessRule(paramId, value),
            QueryOperator.Le => ParameterFilterRuleFactory.CreateLessOrEqualRule(paramId, value),
            QueryOperator.Gt => ParameterFilterRuleFactory.CreateGreaterRule(paramId, value),
            QueryOperator.Ge => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(paramId, value),
            _ => null,
        };
        return rule is not null;
    }

    private static bool TryCreateElementIdRule(ElementId paramId, QueryOperator op, ElementId value, out FilterRule? rule)
    {
        rule = op switch
        {
            QueryOperator.Eq => ParameterFilterRuleFactory.CreateEqualsRule(paramId, value),
            QueryOperator.Ne => ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, value),
            _ => null,
        };
        return rule is not null;
    }

    private static bool TryCreateDoubleRuleFromSample(
        Document doc,
        Parameter sample,
        ElementId paramId,
        QueryOperator op,
        double siValue,
        out FilterRule? rule)
    {
        ForgeTypeId? targetUnit = ResolveSiUnit(doc, sample);
        (double internalValue, double internalTolerance) = ConvertValueWithUnit(siValue, targetUnit);
        return TryCreateDoubleRule(paramId, op, internalValue, internalTolerance, out rule);
    }

    private static bool TryCreateDoubleRule(
        ElementId paramId,
        QueryOperator op,
        double internalValue,
        double internalTolerance,
        out FilterRule? rule)
    {
        rule = op switch
        {
            QueryOperator.Eq => ParameterFilterRuleFactory.CreateEqualsRule(paramId, internalValue, internalTolerance),
            QueryOperator.Ne => ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, internalValue, internalTolerance),
            QueryOperator.Lt => ParameterFilterRuleFactory.CreateLessRule(paramId, internalValue, internalTolerance),
            QueryOperator.Le => ParameterFilterRuleFactory.CreateLessOrEqualRule(paramId, internalValue, internalTolerance),
            QueryOperator.Gt => ParameterFilterRuleFactory.CreateGreaterRule(paramId, internalValue, internalTolerance),
            QueryOperator.Ge => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(paramId, internalValue, internalTolerance),
            _ => null,
        };
        return rule is not null;
    }

    private static (double InternalValue, double InternalTolerance) ConvertSiToInternal(
        Document doc,
        ForgeTypeId dataType,
        double siValue)
    {
        ForgeTypeId? unit = ResolveUnitForDataType(doc, dataType);
        return ConvertValueWithUnit(siValue, unit);
    }

    private static (double InternalValue, double InternalTolerance) ConvertValueWithUnit(double siValue, ForgeTypeId? unit)
    {
        if (unit is not null && !unit.Empty() && UnitUtils.IsUnit(unit))
        {
            double internalValue = UnitUtils.ConvertToInternalUnits(siValue, unit);
            double internalTolerance = Math.Abs(UnitUtils.ConvertToInternalUnits(ParameterFilterEvaluator.DoubleTolerance, unit)
                - UnitUtils.ConvertToInternalUnits(0.0, unit));
            if (internalTolerance <= 0 || double.IsNaN(internalTolerance) || double.IsInfinity(internalTolerance))
            {
                internalTolerance = ParameterFilterEvaluator.DoubleTolerance;
            }

            return (internalValue, internalTolerance);
        }

        return (siValue, ParameterFilterEvaluator.DoubleTolerance);
    }

    private static ForgeTypeId? ResolveSiUnit(Document doc, Parameter parameter)
    {
        ForgeTypeId? dataType = parameter.Definition?.GetDataType();
        if (dataType is not null && !dataType.Empty() && UnitUtils.IsMeasurableSpec(dataType))
        {
            ForgeTypeId? canonical = ResolveCanonicalSiUnit(dataType);
            if (canonical is not null)
            {
                return canonical;
            }

            ForgeTypeId? parameterUnit = TryGetParameterUnitTypeId(parameter);
            if (parameterUnit is not null && !parameterUnit.Empty())
            {
                return parameterUnit;
            }

            return ResolveUnitForDataType(doc, dataType);
        }

        return TryGetParameterUnitTypeId(parameter);
    }

    private static ForgeTypeId? ResolveUnitForDataType(Document doc, ForgeTypeId dataType)
    {
        if (!UnitUtils.IsMeasurableSpec(dataType))
        {
            return null;
        }

        ForgeTypeId? canonical = ResolveCanonicalSiUnit(dataType);
        if (canonical is not null)
        {
            return canonical;
        }

        try
        {
            return doc.GetUnits().GetFormatOptions(dataType).GetUnitTypeId();
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Some measurable specs have no document-level FormatOptions entry.
            return null;
        }
    }

    private static ForgeTypeId? ResolveCanonicalSiUnit(ForgeTypeId dataType)
    {
        if (dataType == SpecTypeId.Length && UnitUtils.IsValidUnit(dataType, UnitTypeId.Meters))
        {
            return UnitTypeId.Meters;
        }

        if (dataType == SpecTypeId.Area && UnitUtils.IsValidUnit(dataType, UnitTypeId.SquareMeters))
        {
            return UnitTypeId.SquareMeters;
        }

        if (dataType == SpecTypeId.Volume && UnitUtils.IsValidUnit(dataType, UnitTypeId.CubicMeters))
        {
            return UnitTypeId.CubicMeters;
        }

        if (dataType == SpecTypeId.Angle && UnitUtils.IsValidUnit(dataType, UnitTypeId.Degrees))
        {
            return UnitTypeId.Degrees;
        }

        return null;
    }

    private static ForgeTypeId? TryGetParameterUnitTypeId(Parameter parameter)
    {
        try
        {
            return parameter.GetUnitTypeId();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revit throws InvalidOperationException when the parameter is not quantified by a unit.
            return null;
        }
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

    private static bool MatchesInMemoryParameters(
        Document doc,
        Element element,
        List<ResolvedParameterFilter> filters)
    {
        ElementType? elementType = null;
        bool typeLoaded = false;

        for (int i = 0; i < filters.Count; i++)
        {
            ResolvedParameterFilter rf = filters[i];
            if (!typeLoaded)
            {
                elementType = GetElementType(doc, element);
                typeLoaded = true;
            }

            Parameter? param = rf.Parameter.FindOn(element, elementType, out _);
            if (param is null)
            {
                return false;
            }

            if (!EvaluateParameterInMemory(doc, param, rf.Filter))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EvaluateParameterInMemory(Document doc, Parameter parameter, ValidatedParameterFilter filter)
    {
        ParameterStorageKind storageKind = DocumentParameterCatalog.MapStorageType(parameter.StorageType);
        ParameterFilterEvaluator.ValidateForStorageType(filter, storageKind);

        switch (storageKind)
        {
            case ParameterStorageKind.Text:
                string? rawText = parameter.HasValue ? parameter.AsString() : null;
                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    ? ParameterFilterEvaluator.EvaluatePresence(filter.Op, parameterExists: true, !string.IsNullOrEmpty(rawText))
                    : filter.Value.TryAsString(out string expectedText)
                        && ParameterFilterEvaluator.EvaluateString(rawText, filter.Op, expectedText);

            case ParameterStorageKind.WholeNumber:
                int? actualInt = parameter.HasValue ? parameter.AsInteger() : null;
                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    ? ParameterFilterEvaluator.EvaluatePresence(filter.Op, parameterExists: true, actualInt.HasValue)
                    : filter.Value.TryAsInt32(out int expectedInt)
                        && ParameterFilterEvaluator.EvaluateInteger(actualInt, filter.Op, expectedInt);

            case ParameterStorageKind.RealNumber:
                double? actualDouble = null;
                if (parameter.HasValue)
                {
                    double raw = parameter.AsDouble();
                    if (!double.IsNaN(raw) && !double.IsInfinity(raw))
                    {
                        ForgeTypeId? unit = ResolveSiUnit(doc, parameter);
                        actualDouble = unit is not null && !unit.Empty() && UnitUtils.IsUnit(unit)
                            ? UnitUtils.ConvertFromInternalUnits(raw, unit)
                            : raw;
                    }
                }

                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    ? ParameterFilterEvaluator.EvaluatePresence(filter.Op, parameterExists: true, actualDouble.HasValue)
                    : filter.Value.TryAsDouble(out double expectedDouble)
                        && ParameterFilterEvaluator.EvaluateDouble(actualDouble, filter.Op, expectedDouble);

            case ParameterStorageKind.ElementId:
                long? actualId = parameter.HasValue && parameter.AsElementId() is { } eid
                    ? RevitElements.ToInt64(eid)
                    : null;
                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    ? ParameterFilterEvaluator.EvaluateElementId(actualId, filter.Op, 0)
                    : filter.Value.TryAsInt64(out long expectedId)
                        && ParameterFilterEvaluator.EvaluateElementId(actualId, filter.Op, expectedId);

            default:
                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    && ParameterFilterEvaluator.EvaluatePresence(filter.Op, parameterExists: true, parameter.HasValue);
        }
    }

    private QueryElementItem ProjectElement(
        Document doc,
        Element element,
        View? view,
        XYZ? projectBasePosition,
        ValidatedElementQuery query,
        List<ResolvedQueryParameter> resolvedFieldParams,
        Dictionary<long, QueryTypeInfo> typeCache,
        Dictionary<long, QueryLevelInfo> levelCache,
        Dictionary<long, CategoryRef> categoryCache)
    {
        ValidatedFieldSelection fields = query.Fields;

        ContractModelText? name = fields.IncludeName
            ? _text.Create(element.Name, DataClass.Technical)
            : null;

        long? categoryId = null;
        if (fields.IncludeCategory && element.Category is { } cat)
        {
            categoryId = RevitElements.ToInt64(cat.Id);
            if (!categoryCache.ContainsKey(categoryId.Value))
            {
                categoryCache[categoryId.Value] = CategoryCatalog.ToRef(cat, _text);
            }
        }

        ElementType? elementType = null;
        bool typeLoaded = false;

        long? typeId = null;
        if (fields.IncludeType)
        {
            elementType = GetElementType(doc, element);
            typeLoaded = true;
            if (elementType is not null)
            {
                string? familyName = elementType.FamilyName;
                typeId = RevitElements.ToInt64(elementType.Id);
                if (!typeCache.ContainsKey(typeId.Value))
                {
                    typeCache[typeId.Value] = new QueryTypeInfo(
                        _text.Create(elementType.Name, DataClass.Technical),
                        string.IsNullOrEmpty(familyName) ? null : _text.Create(familyName, DataClass.Technical));
                }
            }
        }

        long? levelId = null;
        if (fields.IncludeLevel && ResolveElementLevel(doc, element) is { } levelEntry)
        {
            levelId = RevitElements.ToInt64(levelEntry.Id);
            if (!levelCache.ContainsKey(levelId.Value))
            {
                levelCache[levelId.Value] = new QueryLevelInfo(_text.Create(levelEntry.Name, DataClass.Technical));
            }
        }

        bool? isElementType = query.IncludeTypes ? element is ElementType : null;

        ElementBoundingBox? boundingBox = fields.IncludeBoundingBox && projectBasePosition is not null
            ? ReadBoundingBox(element, view, projectBasePosition)
            : null;

        ElementLocation? location = fields.IncludeLocation && projectBasePosition is not null
            ? ReadLocation(element, projectBasePosition)
            : null;

        IReadOnlyList<ContractParameterValue>? parameters = null;
        if (resolvedFieldParams.Count > 0)
        {
            if (!typeLoaded)
            {
                elementType = GetElementType(doc, element);
            }

            var list = new List<ContractParameterValue>(resolvedFieldParams.Count);
            for (int i = 0; i < resolvedFieldParams.Count; i++)
            {
                Parameter? param = resolvedFieldParams[i].FindOn(element, elementType, out bool isInstance);
                if (param is not null)
                {
                    list.Add(_parameterReader.Read(doc, param, isInstance));
                }
            }

            parameters = list;
        }

        return new QueryElementItem(
            new CompactElementRef(RevitElements.ToInt64(element.Id), fields.IncludeUniqueId ? element.UniqueId : null),
            name,
            categoryId,
            typeId,
            levelId,
            isElementType,
            boundingBox,
            location,
            parameters);
    }

    private static ElementType? GetElementType(Document doc, Element element)
    {
        ElementId typeId = element.GetTypeId();
        return typeId is not null && typeId != ElementId.InvalidElementId
            ? doc.GetElement(typeId) as ElementType
            : null;
    }

    private static Level? ResolveElementLevel(Document doc, Element element)
    {
        ElementId levelId = element.LevelId;
        if (levelId is not null && levelId != ElementId.InvalidElementId && doc.GetElement(levelId) is Level level)
        {
            return level;
        }

        if (element is View { GenLevel: { } genLevel })
        {
            return genLevel;
        }

        return null;
    }

    private static ElementBoundingBox? ReadBoundingBox(Element element, View? view, XYZ projectBasePosition)
    {
        BoundingBoxXYZ? bb = element.get_BoundingBox(view);
        if (bb is null)
        {
            return null;
        }

        XYZ min;
        XYZ max;
        if (bb.Transform is null || bb.Transform.IsIdentity)
        {
            min = bb.Min;
            max = bb.Max;
        }
        else
        {
            ComputeTransformedBounds(bb.Min, bb.Max, bb.Transform, out min, out max);
        }

        return new ElementBoundingBox(
            ToProjectMetres(min, projectBasePosition),
            ToProjectMetres(max, projectBasePosition));
    }

    private static void ComputeTransformedBounds(XYZ localMin, XYZ localMax, Transform transform, out XYZ min, out XYZ max)
    {
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        double maxZ = double.NegativeInfinity;

        double[] xs = [localMin.X, localMax.X];
        double[] ys = [localMin.Y, localMax.Y];
        double[] zs = [localMin.Z, localMax.Z];

        for (int ix = 0; ix < 2; ix++)
        {
            for (int iy = 0; iy < 2; iy++)
            {
                for (int iz = 0; iz < 2; iz++)
                {
                    XYZ pt = transform.OfPoint(new XYZ(xs[ix], ys[iy], zs[iz]));
                    if (pt.X < minX) { minX = pt.X; }
                    if (pt.Y < minY) { minY = pt.Y; }
                    if (pt.Z < minZ) { minZ = pt.Z; }
                    if (pt.X > maxX) { maxX = pt.X; }
                    if (pt.Y > maxY) { maxY = pt.Y; }
                    if (pt.Z > maxZ) { maxZ = pt.Z; }
                }
            }
        }

        min = new XYZ(minX, minY, minZ);
        max = new XYZ(maxX, maxY, maxZ);
    }

    private static ElementLocation? ReadLocation(Element element, XYZ projectBasePosition)
    {
        Location? location = element.Location;
        if (location is LocationPoint lp && lp.Point is not null)
        {
            double? rotation = null;
            try
            {
                double rawRotation = lp.Rotation;
                if (!double.IsNaN(rawRotation) && !double.IsInfinity(rawRotation))
                {
                    rotation = Quantities.RoundAngle(rawRotation * (180.0 / Math.PI));
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // Some Revit elements with a LocationPoint do not define a rotation angle.
            }

            return new ElementLocation(
                ElementLocationKinds.Point,
                Point: ToProjectMetres(lp.Point, projectBasePosition),
                Rotation: rotation);
        }

        if (location is LocationCurve lc && lc.Curve is { } curve)
        {
            double length = Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(curve.Length, UnitTypeId.Meters));
            IReadOnlyList<double>? start = curve.IsBound ? ToProjectMetres(curve.GetEndPoint(0), projectBasePosition) : null;
            IReadOnlyList<double>? end = curve.IsBound ? ToProjectMetres(curve.GetEndPoint(1), projectBasePosition) : null;
            return new ElementLocation(
                ElementLocationKinds.Curve,
                Start: start,
                End: end,
                Length: length);
        }

        return null;
    }

    private static double[] ToProjectMetres(XYZ internalPoint, XYZ projectBasePosition) =>
    [
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.X - projectBasePosition.X, UnitTypeId.Meters)),
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.Y - projectBasePosition.Y, UnitTypeId.Meters)),
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.Z - projectBasePosition.Z, UnitTypeId.Meters)),
    ];

    /// <summary>Sorted candidate ids of one query at one model version, and the parameter filters left to evaluate in memory.</summary>
    /// <param name="Version">Model version the ids were collected at.</param>
    /// <param name="Ids">Candidate ids, ascending.</param>
    /// <param name="InMemoryFilters">Filters that could not be pushed down to Revit.</param>
    private sealed record SortedIdEntry(string Version, List<long> Ids, List<ResolvedParameterFilter> InMemoryFilters);

    /// <summary>
    /// Small bounded cache of sorted candidate ids, keyed by the query (without paging and field selection) and the model
    /// version: the next pages of a query reuse the ids while the model does not change. Oldest entries leave first.
    /// </summary>
    private sealed class SortedIdCache
    {
        private const int MaxEntries = 4;
        private const int MaxIdsPerEntry = 400_000;

        private readonly object _gate = new();
        private readonly List<(string Key, SortedIdEntry Entry)> _entries = [];

        /// <summary>Builds the cache key of a query at a model version; paging and projected fields are not part of it.</summary>
        /// <param name="modelVersion">Model version token.</param>
        /// <param name="query">Validated query.</param>
        /// <returns>The key.</returns>
        public static string KeyOf(string modelVersion, ValidatedElementQuery query)
        {
            var key = new StringBuilder(modelVersion);
            _ = key.Append('|').Append(string.Join(",", query.Categories));
            _ = key.Append('|').Append(string.Join(",", query.Classes.Select(c => c.Name)));
            _ = key.Append('|').Append(query.FamilyName).Append('|').Append(query.TypeName);
            _ = key.Append('|').Append(query.LevelId).Append('|').Append(query.ViewId).Append('|').Append(query.IncludeTypes);
            if (query.BoundingBox is { } box)
            {
                _ = key.Append("|box:").Append(box.MinX.ToString("R", CultureInfo.InvariantCulture));
                foreach (double value in new[] { box.MinY, box.MinZ, box.MaxX, box.MaxY, box.MaxZ })
                {
                    _ = key.Append(',').Append(value.ToString("R", CultureInfo.InvariantCulture));
                }

                _ = key.Append(',').Append((int)box.Mode);
            }

            foreach (ValidatedParameterFilter filter in query.ParameterFilters)
            {
                _ = key.Append("|f:").Append(filter.RawParameter.Length).Append(':').Append(filter.RawParameter).Append(':').Append((int)filter.Op).Append(':').Append((int)filter.Value.Kind).Append(':');
                if (filter.Value.TryAsString(out string text))
                {
                    _ = key.Append(text.Length).Append(':').Append(text);
                }
                else if (filter.Value.TryAsInt64(out long whole))
                {
                    _ = key.Append(whole.ToString(CultureInfo.InvariantCulture));
                }
                else if (filter.Value.TryAsDouble(out double real))
                {
                    _ = key.Append(real.ToString("R", CultureInfo.InvariantCulture));
                }
                else
                {
                    _ = key.Append(filter.Value.TryAsInt32(out int flag) ? flag.ToString(CultureInfo.InvariantCulture) : "-");
                }
            }

            return key.ToString();
        }

        /// <summary>Looks an entry up.</summary>
        /// <param name="key">Cache key.</param>
        /// <param name="entry">The entry when found.</param>
        /// <returns>True when found.</returns>
        public bool TryGet(string key, out SortedIdEntry entry)
        {
            lock (_gate)
            {
                foreach ((string entryKey, SortedIdEntry candidate) in _entries)
                {
                    if (string.Equals(entryKey, key, StringComparison.Ordinal))
                    {
                        entry = candidate;
                        return true;
                    }
                }
            }

            entry = null!;
            return false;
        }

        /// <summary>Adds an entry, dropping the oldest ones; lists that are too large are not kept.</summary>
        /// <param name="key">Cache key.</param>
        /// <param name="entry">The entry.</param>
        public void Add(string key, SortedIdEntry entry)
        {
            if (entry.Ids.Count > MaxIdsPerEntry)
            {
                return;
            }

            // Entries of another model version can never be used again.
            lock (_gate)
            {
                _ = _entries.RemoveAll(e => !string.Equals(e.Entry.Version, entry.Version, StringComparison.Ordinal) || string.Equals(e.Key, key, StringComparison.Ordinal));
                _entries.Add((key, entry));
                while (_entries.Count > MaxEntries)
                {
                    _entries.RemoveAt(0);
                }
            }
        }
    }

    private sealed record ResolvedParameterFilter(
        ValidatedParameterFilter Filter,
        ResolvedQueryParameter Parameter);
}
