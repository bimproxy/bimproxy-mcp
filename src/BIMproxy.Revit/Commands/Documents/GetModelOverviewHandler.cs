// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Rules;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Commands.Coordination;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Rules;
using BIMproxy.Revit.Tools;
using Microsoft.Extensions.Logging;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>
/// <c>get_model_overview</c>: one compact call giving the AI a complete orientation on the active or targeted
/// Revit model using quick filters only (no parameter reads in loops).
/// </summary>
public sealed class GetModelOverviewHandler : RevitToolHandler<GetModelOverviewRequest, ModelOverviewResult>
{
    // Fixed, documented list of the 18 main categories matching GetModelOverviewTool.MainCategoryIds.
    private static readonly BuiltInCategory[] MainCategories =
    [
        BuiltInCategory.OST_Walls,
        BuiltInCategory.OST_Floors,
        BuiltInCategory.OST_Roofs,
        BuiltInCategory.OST_Ceilings,
        BuiltInCategory.OST_Doors,
        BuiltInCategory.OST_Windows,
        BuiltInCategory.OST_Rooms,
        BuiltInCategory.OST_Columns,
        BuiltInCategory.OST_StructuralColumns,
        BuiltInCategory.OST_StructuralFraming,
        BuiltInCategory.OST_Stairs,
        BuiltInCategory.OST_StairsRailing,
        BuiltInCategory.OST_Furniture,
        BuiltInCategory.OST_DuctCurves,
        BuiltInCategory.OST_PipeCurves,
        BuiltInCategory.OST_CableTray,
        BuiltInCategory.OST_LightingFixtures,
        BuiltInCategory.OST_GenericModel,
    ];

    // The drawing categories whose types in use are listed; same order as GetModelOverviewTool.TypeCategoryIds.
    private static readonly BuiltInCategory[] TypeCategories =
    [
        BuiltInCategory.OST_Walls,
        BuiltInCategory.OST_Floors,
        BuiltInCategory.OST_Ceilings,
        BuiltInCategory.OST_Roofs,
        BuiltInCategory.OST_Doors,
        BuiltInCategory.OST_Windows,
    ];

    private readonly ModelTextFactory _text;
    private readonly ILogger<GetModelOverviewHandler> _logger;
    private readonly ProjectRulesProvider _rules;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="logger">Logger for per-block Debug durations and failure warnings.</param>
    /// <param name="rules">Project rules provider.</param>
    public GetModelOverviewHandler(ToolHandlerServices services, ModelTextFactory text, ILogger<GetModelOverviewHandler> logger, ProjectRulesProvider rules)
        : base(services)
    {
        _rules = rules;
        _text = text;
        _logger = logger;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetModelOverviewTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetModelOverviewRequest> RequestTypeInfo => ContractsJsonContext.Default.GetModelOverviewRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ModelOverviewResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseModelOverviewResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    private OverviewRules ReadRules(Document doc)
    {
        ProjectRulesParseResult? result = _rules.Get(doc);
        if (result is null)
        {
            return new OverviewRules(Present: false);
        }

        if (result.Rules is not { } rules)
        {
            return new OverviewRules(true, false, result.Errors.Select(e => _text.Create(e, DataClass.FreeText)).ToList());
        }

        return new OverviewRules(
            true,
            true,
            [],
            rules.Naming.Count,
            rules.RequiredParameters.Count,
            rules.Guidance is null ? null : _text.Create(rules.Guidance, DataClass.FreeText));
    }

    /// <inheritdoc />
    protected override ModelOverviewResult Execute(ToolCall<GetModelOverviewRequest> toolCall)
    {
        Document doc = toolCall.Document.Document;
        CancellationToken cancellationToken = toolCall.CancellationToken;

        bool withhold = !doc.IsFamilyDocument && CoordinationSupport.Withholds(toolCall.Egress.Level);
        if (withhold)
        {
            CoordinationSupport.WarnWithheld(toolCall.Warn);
        }

        var sources = new OverviewSources(
            IsFamilyDocument: doc.IsFamilyDocument,
            ReadDocument: () => ReadDocument(doc),
            ReadCoordinates: () => DocumentFacts.GetCoordinates(doc, withhold),
            ReadLevels: () => ReadLevels(doc),
            ReadPhases: () => ReadPhases(doc),
            ReadWorksharing: () => WorksetReader.ReadSummary(doc),
            ReadLinks: () => LinkReader.ReadCounts(doc),
            ReadElementCounts: () => ReadElementCounts(doc, cancellationToken),
            ReadViews: () => ViewReader.CountViewsByKind(doc),
            ReadSheets: () => ViewReader.CountSheets(doc),
            ReadRules: () => ReadRules(doc),
            ReadGrids: () => ReadGrids(doc, cancellationToken),
            ReadTypes: () => ReadTypes(doc, cancellationToken));

        return ModelOverviewAssembler.Build(sources, toolCall.Warn, _logger, cancellationToken);
    }

    private static OverviewDocument ReadDocument(Document doc) => new(
        DocumentFacts.GetKind(doc),
        DocumentFacts.GetSavedInRevitVersion(doc),
        doc.IsWorkshared,
        doc.IsModified,
        DocumentFacts.GetLengthUnit(doc));

    private List<OverviewLevelItem> ReadLevels(Document doc)
    {
        List<Level> levels = LevelReader.ReadSorted(doc);
        double projectBaseZ = LevelReader.GetProjectBaseZ(doc);
        var items = new List<OverviewLevelItem>(levels.Count);
        foreach (Level level in levels)
        {
            items.Add(new OverviewLevelItem(
                RevitElements.ToRef(level),
                _text.Create(level.Name, DataClass.Technical),
                LevelReader.ToProjectElevationMetres(level, projectBaseZ)));
        }

        return items;
    }

    private List<ModelText> ReadPhases(Document doc)
    {
        List<(Phase Phase, int Sequence)> phases = PhaseReader.ReadInSequenceOrder(doc);
        var names = new List<ModelText>(phases.Count);
        foreach ((Phase phase, int _) in phases)
        {
            names.Add(_text.Create(phase.Name, DataClass.Technical));
        }

        return names;
    }

    private List<OverviewCategoryCount> ReadElementCounts(Document doc, CancellationToken cancellationToken)
    {
        var counts = new List<OverviewCategoryCount>();
        foreach (BuiltInCategory builtIn in MainCategories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = CategoryCatalog.CountInstances(doc, builtIn);
            if (count <= 0)
            {
                continue;
            }

            CategoryRef categoryRef = ToCategoryRef(doc, builtIn);
            counts.Add(new OverviewCategoryCount(categoryRef, count));
        }

        return counts;
    }

    private CategoryRef ToCategoryRef(Document doc, BuiltInCategory builtIn)
    {
        Category? category = Category.GetCategory(doc, builtIn);
        return category is not null
            ? CategoryCatalog.ToRef(category, _text)
            : new CategoryRef(
                builtIn.ToString(),
                _text.Create(CategoryCatalog.TryGetRevitLabel(builtIn) ?? builtIn.ToString(), DataClass.Technical));
    }

    private List<OverviewGridItem> ReadGrids(Document doc, CancellationToken cancellationToken)
    {
        Transform internalToProject = AnalysisSupport.InternalToProject(doc);
        using var collector = new FilteredElementCollector(doc);
        var items = new List<OverviewGridItem>();
        foreach (Grid grid in collector.OfClass(typeof(Grid)).Cast<Grid>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ElementRef element = RevitElements.ToRef(grid);
            ModelText name = _text.Create(grid.Name, DataClass.Technical);

            // A segment of a multi-segment grid is a Grid of its own, with a name shared by the whole line.
            bool multiSegment = RevitElements.ToInt64(MultiSegmentGrid.GetMultiSegementGridId(grid)) > 0;
            if (!multiSegment && !grid.IsCurved && grid.Curve is Line line)
            {
                items.Add(new OverviewGridItem(
                    element,
                    name,
                    PlanPoint(internalToProject, line.GetEndPoint(0)),
                    PlanPoint(internalToProject, line.GetEndPoint(1))));
            }
            else
            {
                items.Add(new OverviewGridItem(element, name, Curved: true));
            }
        }

        return items;
    }

    private static double[] PlanPoint(Transform internalToProject, XYZ point)
    {
        XYZ p = internalToProject.OfPoint(point);
        return [AnalysisSupport.Metres(p.X), AnalysisSupport.Metres(p.Y)];
    }

    private List<(CategoryRef Category, IReadOnlyList<OverviewTypeItem> Types)> ReadTypes(Document doc, CancellationToken cancellationToken)
    {
        var groups = new List<(CategoryRef Category, IReadOnlyList<OverviewTypeItem> Types)>();
        foreach (BuiltInCategory builtIn in TypeCategories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // One pass over the instances: only the type id of each is read, no geometry and no parameter.
            var counts = new Dictionary<long, int>();
            using (var collector = new FilteredElementCollector(doc))
            {
                foreach (Element instance in collector.OfCategory(builtIn).WhereElementIsNotElementType())
                {
                    using (instance)
                    {
                        long typeId = RevitElements.ToInt64(instance.GetTypeId());
                        if (typeId > 0)
                        {
                            counts[typeId] = counts.TryGetValue(typeId, out int n) ? n + 1 : 1;
                        }
                    }
                }
            }

            if (counts.Count == 0)
            {
                continue;
            }

            var items = new List<OverviewTypeItem>(counts.Count);
            foreach (KeyValuePair<long, int> entry in counts)
            {
                if (doc.GetElement(new ElementId(entry.Key)) is ElementType type)
                {
                    items.Add(new OverviewTypeItem(entry.Key, _text.Create(type.Name, DataClass.Technical), entry.Value));
                }
            }

            if (items.Count > 0)
            {
                groups.Add((ToCategoryRef(doc, builtIn), items));
            }
        }

        return groups;
    }
}
