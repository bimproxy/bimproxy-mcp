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
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary>Handler for <c>material_takeoff</c> (materials, Read): areas and volumes per material and per category.</summary>
public sealed class MaterialTakeoffHandler : RevitToolHandler<MaterialTakeoffRequest, MaterialTakeoffResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public MaterialTakeoffHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MaterialTools.MaterialTakeoff;

    /// <inheritdoc />
    protected override JsonTypeInfo<MaterialTakeoffRequest> RequestTypeInfo => ContractsJsonContext.Default.MaterialTakeoffRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<MaterialTakeoffResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseMaterialTakeoffResult;

    /// <inheritdoc />
    protected override MaterialTakeoffResult Execute(ToolCall<MaterialTakeoffRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        MaterialTakeoffRequest request = toolCall.Request;
        bool includePaint = request.IncludePaint != false;
        List<Element> elements = Collect(document, request);

        var byMaterial = new Dictionary<long, Totals>();
        var byCategory = new Dictionary<long, (Category Category, Totals Totals)>();
        int measured = 0;
        foreach (Element element in elements)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            var own = new Totals();
            var counted = new HashSet<long>();

            // Element.GetMaterialIds, GetMaterialArea, GetMaterialVolume: since Revit 2014.
            foreach (ElementId materialId in element.GetMaterialIds(false))
            {
                double area = element.GetMaterialArea(materialId, false);
                double volume = element.GetMaterialVolume(materialId);
                Totals row = Row(byMaterial, materialId);
                row.Area += area;
                row.Volume += volume;
                if (counted.Add(RevitElements.ToInt64(materialId)))
                {
                    row.Elements++;
                }
                own.Area += area;
                own.Volume += volume;
                own.Elements++;
            }

            if (includePaint)
            {
                foreach ((ElementId materialId, double area) in PaintedAreas(element))
                {
                    Totals row = Row(byMaterial, materialId);
                    row.Painted += area;
                    if (counted.Add(RevitElements.ToInt64(materialId)))
                    {
                        row.Elements++;
                    }

                    own.Painted += area;
                    own.Elements++;
                }
            }

            if (own.Elements > 0)
            {
                measured++;
                if (element.Category is { } category)
                {
                    long key = RevitElements.ToInt64(category.Id);
                    if (!byCategory.TryGetValue(key, out (Category Category, Totals Totals) entry))
                    {
                        entry = (category, new Totals());
                        byCategory[key] = entry;
                    }

                    entry.Totals.Area += own.Area;
                    entry.Totals.Volume += own.Volume;
                    entry.Totals.Painted += own.Painted;
                    entry.Totals.Elements++;
                }
            }
        }

        var rows = byMaterial
            .Select(kv => (Id: kv.Key, Material: document.GetElement(new ElementId(kv.Key)), Totals: kv.Value))
            .Where(r => r.Material is not null)
            .OrderBy(r => r.Material!.Name, StringComparer.Ordinal)
            .ThenBy(r => r.Id)
            .ToList();

        Page<MaterialQuantity> page = Paginator.Paginate(rows, window, r => new MaterialQuantity(
            RevitElements.ToRef(r.Material!),
            _text.Create(r.Material!.Name, DataClass.Technical),
            SquareMetres(r.Totals.Area),
            CubicMetres(r.Totals.Volume),
            SquareMetres(r.Totals.Painted),
            r.Totals.Elements));

        List<MaterialCategoryTotal> categories = byCategory.Values
            .OrderBy(c => c.Category.Name, StringComparer.Ordinal)
            .Select(c => new MaterialCategoryTotal(
                CategoryCatalog.ToRef(c.Category, _text),
                c.Totals.Elements,
                SquareMetres(c.Totals.Area),
                CubicMetres(c.Totals.Volume),
                SquareMetres(c.Totals.Painted)))
            .ToList();

        return new MaterialTakeoffResult(
            page.Items,
            page.TotalCount,
            page.NextCursor,
            measured,
            SquareMetres(rows.Sum(r => r.Totals.Area)),
            CubicMetres(rows.Sum(r => r.Totals.Volume)),
            SquareMetres(rows.Sum(r => r.Totals.Painted)),
            categories);
    }

    private static Totals Row(Dictionary<long, Totals> rows, ElementId materialId)
    {
        long key = RevitElements.ToInt64(materialId);
        if (!rows.TryGetValue(key, out Totals? row))
        {
            row = new Totals();
            rows[key] = row;
        }

        return row;
    }

    private static List<(ElementId Material, double Area)> PaintedAreas(Element element)
    {
        var result = new List<(ElementId, double)>();
        try
        {
            foreach (ElementId materialId in element.GetMaterialIds(true))
            {
                result.Add((materialId, element.GetMaterialArea(materialId, true)));
            }
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // The element does not support paint: it has no painted area.
            result.Clear();
        }

        return result;
    }

    private List<Element> Collect(Document document, MaterialTakeoffRequest request)
    {
        bool hasIds = request.Ids is { Count: > 0 };
        bool hasCategories = request.Categories is { Count: > 0 };
        if (hasIds == hasCategories)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give either 'ids' or 'categories'.", "Pass the elements to measure, or the categories (with an optional 'levelId').");
        }

        if (hasIds)
        {
            IReadOnlyList<long> ids = request.Ids!;
            if (ids.Count > MaterialTools.MaxTakeoffIds)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "At most 1000 'ids' per call.", "Measure by 'categories', or split the ids into several calls.");
            }

            if (request.LevelId is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'levelId' works with 'categories' only.", "Remove 'levelId', or measure by 'categories'.");
            }

            var list = new List<Element>(ids.Count);
            foreach (long id in ids.Distinct())
            {
                Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
                if (element is null)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "An element id does not exist in the document.", "Verify the ids with query_elements.");
                }

                list.Add(element);
            }

            return list;
        }

        List<BuiltInCategory> builtIns = request.Categories!.Distinct().Select(_categories.ResolveOrThrow).ToList();
        using var source = new FilteredElementCollector(document);
        FilteredElementCollector collector = source
            .WherePasses(new ElementMulticategoryFilter(builtIns))
            .WhereElementIsNotElementType();
        if (request.LevelId is { } levelId)
        {
            if (document.GetElement(new ElementId(levelId)) is not Level)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'levelId' is not a level of this document.", "Use an id from list_levels.");
            }

            collector = collector.WherePasses(new ElementLevelFilter(new ElementId(levelId)));
        }

        return collector.ToList();
    }

    private static double SquareMetres(double squareFeet) =>
        RevitUnits.ToRoundedSquareMetres(squareFeet);

    private static double CubicMetres(double cubicFeet) =>
        RevitUnits.ToRoundedCubicMetres(cubicFeet);

    private sealed class Totals
    {
        public double Area { get; set; }

        public double Volume { get; set; }

        public double Painted { get; set; }

        public int Elements { get; set; }
    }
}
