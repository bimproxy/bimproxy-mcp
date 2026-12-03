// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>Handler for <c>model_statistics</c> (analysis, Read): counts, warnings, in-place families, CAD imports, groups.</summary>
public sealed class ModelStatisticsHandler : RevitToolHandler<ModelStatisticsRequest, ModelStatisticsResult>
{
    private const int ComplexityElementCap = 5000;
    private const int FirstIdsPerWarning = 3;
    private const int CancellationStep = 500;
    private const string NoName = "-";

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ModelStatisticsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnalysisTools.ModelStatistics;

    /// <inheritdoc />
    protected override JsonTypeInfo<ModelStatisticsRequest> RequestTypeInfo => ContractsJsonContext.Default.ModelStatisticsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ModelStatisticsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseModelStatisticsResult;

    /// <inheritdoc />
    protected override ModelStatisticsResult Execute(ToolCall<ModelStatisticsRequest> toolCall)
    {
        Document document = toolCall.Document.Document;
        int top = AnalysisRules.ValidateTop(toolCall.Request.Top);

        var typeNames = new Dictionary<long, (string Family, string Type)>();
        var levelNames = new Dictionary<long, string>();
        var worksetNames = new Dictionary<long, string>();
        WorksetTable? worksets = document.IsWorkshared ? document.GetWorksetTable() : null;

        // Counters only: the elements are streamed and not kept (their ids are kept only for the complexity option).
        var categoryKeys = new Dictionary<(long? Id, string Name), int>();
        var familyKeys = new Dictionary<(long? Id, string Name), int>();
        var typeKeys = new Dictionary<(long? Id, string Name), int>();
        var levelKeys = new Dictionary<(long? Id, string Name), int>();
        var worksetKeys = new Dictionary<(long? Id, string Name), int>();
        var inPlaceKeys = new Dictionary<(long? Id, string Name), int>();
        var complexityIds = new List<ElementId>();
        var inPlaceBySymbol = new Dictionary<long, (long Id, string Name)?>();
        bool wantComplexity = toolCall.Request.GeometryComplexity == true;
        int total = 0;
        int inPlaceCount = 0;
        int withoutLevel = 0;
        using var statisticsCollector = new FilteredElementCollector(document);
        foreach (Element element in statisticsCollector.WhereElementIsNotElementType())
        {
            if (total % CancellationStep == 0)
            {
                toolCall.CancellationToken.ThrowIfCancellationRequested();
            }

            if (element.Category is not { CategoryType: CategoryType.Model } elementCategory)
            {
                continue;
            }

            total++;
            if (wantComplexity)
            {
                complexityIds.Add(element.Id);
            }

            Increment(categoryKeys, (RevitElements.ToInt64(elementCategory.Id), elementCategory.Name));

            ElementId typeId = element.GetTypeId();
            long typeKey = RevitElements.ToInt64(typeId);
            if (!typeNames.TryGetValue(typeKey, out (string Family, string Type) names))
            {
                names = document.GetElement(typeId) is ElementType type ? (type.FamilyName, type.Name) : (NoName, NoName);
                typeNames[typeKey] = names;
            }

            Increment(familyKeys, (null, names.Family));
            Increment(typeKeys, (typeKey > 0 ? typeKey : null, names.Family + ": " + names.Type));

            ElementId levelId = element.LevelId;
            if (levelId == ElementId.InvalidElementId)
            {
                withoutLevel++;
            }
            else
            {
                long levelKey = RevitElements.ToInt64(levelId);
                if (!levelNames.TryGetValue(levelKey, out string? levelName))
                {
                    levelName = document.GetElement(levelId)?.Name ?? NoName;
                    levelNames[levelKey] = levelName;
                }

                Increment(levelKeys, (levelKey, levelName));
            }

            if (worksets is not null)
            {
                long worksetKey = element.WorksetId.IntegerValue;
                if (!worksetNames.TryGetValue(worksetKey, out string? worksetName))
                {
                    worksetName = worksets.GetWorkset(element.WorksetId)?.Name ?? NoName;
                    worksetNames[worksetKey] = worksetName;
                }

                Increment(worksetKeys, (worksetKey, worksetName));
            }

            // IsInPlace belongs to the family: it is read once per symbol, not once per instance.
            if (element is FamilyInstance instance)
            {
                if (!inPlaceBySymbol.TryGetValue(typeKey, out (long Id, string Name)? inPlaceFamily))
                {
                    Family? family = instance.Symbol?.Family;
                    inPlaceFamily = family is { IsInPlace: true } ? (RevitElements.ToInt64(family.Id), family.Name) : null;
                    inPlaceBySymbol[typeKey] = inPlaceFamily;
                }

                if (inPlaceFamily is { } known)
                {
                    inPlaceCount++;
                    Increment(inPlaceKeys, (known.Id, known.Name));
                }
            }
        }

        (int warningCount, List<WarningGroup> warnings) = SummariseWarnings(document, top);
        (int imported, int linked) = CountCad(document);
        return new ModelStatisticsResult(
            total,
            Entries(categoryKeys, top),
            Entries(familyKeys, top),
            Entries(typeKeys, top),
            Entries(levelKeys, top),
            withoutLevel,
            worksets is null ? null : Entries(worksetKeys, top),
            warningCount,
            warnings,
            inPlaceCount,
            Entries(inPlaceKeys, top),
            imported,
            linked,
            CountOf(document, typeof(Group)),
            CountOf(document, typeof(GroupType)),
            FileSize(document),
            wantComplexity ? Complexity(toolCall, document, complexityIds, top) : null);
    }

    private static int CountOf(Document document, Type type)
    {
        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(type).GetElementCount();
    }

    private static (int Imported, int Linked) CountCad(Document document)
    {
        int imported = 0;
        int linked = 0;
        using var collector = new FilteredElementCollector(document);
        foreach (ImportInstance instance in collector.OfClass(typeof(ImportInstance)).Cast<ImportInstance>())
        {
            if (instance.IsLinked)
            {
                linked++;
            }
            else
            {
                imported++;
            }
        }

        return (imported, linked);
    }

    private static long? FileSize(Document document)
    {
        string path = document.PathName;
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var file = new FileInfo(path);
        return file.Exists ? file.Length : null;
    }

    private (int Count, List<WarningGroup> Groups) SummariseWarnings(Document document, int top)
    {
        // Document.GetWarnings / FailureMessage.GetDescriptionText / GetFailingElements: since Revit 2018.
        IList<FailureMessage> all = document.GetWarnings();
        List<WarningGroup> groups = all
            .GroupBy(w => w.GetDescriptionText(), StringComparer.Ordinal)
            .Select(g => new
            {
                Description = g.Key,
                Count = g.Count(),
                Ids = g.SelectMany(w => w.GetFailingElements()).Select(RevitElements.ToInt64).Distinct().Take(FirstIdsPerWarning).ToList(),
            })
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Description, StringComparer.Ordinal)
            .Take(top)
            .Select(g => new WarningGroup(_text.Create(g.Description, DataClass.FreeText), g.Count, g.Ids))
            .ToList();
        return (all.Count, groups);
    }

    private static void Increment(Dictionary<(long? Id, string Name), int> counts, (long? Id, string Name) key) =>
        counts[key] = counts.TryGetValue(key, out int count) ? count + 1 : 1;

    private List<ComplexityEntry> Complexity(ToolCall<ModelStatisticsRequest> toolCall, Document document, List<ElementId> ids, int top)
    {
        if (ids.Count > ComplexityElementCap)
        {
            toolCall.Warn("complexity_capped", "Geometry complexity was computed for the first " + ComplexityElementCap + " elements only.");
        }

        var rows = new List<(Element Element, int Faces, int Edges)>();
        using var options = new Options { ComputeReferences = false, IncludeNonVisibleObjects = false, DetailLevel = ViewDetailLevel.Coarse };
        foreach (ElementId id in ids.OrderBy(RevitElements.ToInt64).Take(ComplexityElementCap))
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            if (document.GetElement(id) is not { } element)
            {
                continue;
            }

            List<Solid> solids = AnalysisSupport.GetSolids(element, options);
            if (solids.Count > 0)
            {
                rows.Add((element, solids.Sum(s => s.Faces.Size), solids.Sum(s => s.Edges.Size)));
            }
        }

        return rows
            .OrderByDescending(r => r.Faces)
            .ThenByDescending(r => r.Edges)
            .ThenBy(r => RevitElements.ToInt64(r.Element.Id))
            .Take(top)
            .Select(r => new ComplexityEntry(RevitElements.ToRef(r.Element), _text.Create(r.Element.Category?.Name, DataClass.Technical), r.Faces, r.Edges))
            .ToList();
    }

    private List<CountEntry> Entries(Dictionary<(long? Id, string Name), int> counts, int top) =>
        AnalysisRules.TopCounts(counts, top)
            .Select(r => new CountEntry(r.Id, _text.Create(r.Name, DataClass.Technical), r.Count))
            .ToList();
}
