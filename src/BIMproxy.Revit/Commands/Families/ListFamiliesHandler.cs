// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>Reads the element types of a document, shared by <c>list_families</c> and <c>list_types</c>.</summary>
internal static class TypeReader
{
    /// <summary>Reads the types of model and annotation categories, optionally of one category.</summary>
    /// <param name="document">Document.</param>
    /// <param name="categories">Category catalog.</param>
    /// <param name="category">Requested category, or null.</param>
    /// <returns>The types.</returns>
    public static List<ElementType> Read(Document document, CategoryCatalog categories, string? category)
    {
        BuiltInCategory? only = category is null ? null : categories.ResolveOrThrow(category);
        using var source = new FilteredElementCollector(document);
        FilteredElementCollector collector = source.WhereElementIsElementType();
        if (only is { } builtIn)
        {
            collector = collector.OfCategory(builtIn);
        }

        return collector
            .OfType<ElementType>()
            .Where(t => t.Category is { CategoryType: CategoryType.Model or CategoryType.Annotation } && !string.IsNullOrEmpty(t.FamilyName))
            .ToList();
    }

    /// <summary>Gets the ordering key of a category.</summary>
    /// <param name="category">The category.</param>
    /// <returns>Its built-in id.</returns>
    public static string CategoryKey(Category category) => category.BuiltInCategory.ToString();
}

/// <summary>Handler for <c>list_families</c>.</summary>
public sealed class ListFamiliesHandler : RevitToolHandler<ListFamiliesRequest, Page<FamilyInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public ListFamiliesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
        _categories = categories;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListFamiliesTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListFamiliesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListFamiliesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<FamilyInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageFamilyInfo;

    /// <inheritdoc />
    protected override Page<FamilyInfo> Execute(ToolCall<ListFamiliesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        List<ElementType> types = TypeReader.Read(toolCall.Document.Document, _categories, toolCall.Request.Category);

        var families = types
            .GroupBy(t => t is FamilySymbol symbol
                ? "F" + RevitElements.ToInt64(symbol.Family.Id)
                : "S" + TypeReader.CategoryKey(t.Category) + "|" + t.FamilyName)
            .Select(g => (First: g.First(), Count: g.Count()))
            .OrderBy(f => TypeReader.CategoryKey(f.First.Category), StringComparer.Ordinal)
            .ThenBy(f => f.First.FamilyName, StringComparer.Ordinal)
            .ToList();

        return Paginator.Paginate(families, window, f => new FamilyInfo(
            _text.Create(f.First.FamilyName, DataClass.Technical),
            CategoryCatalog.ToRef(f.First.Category, _text),
            f.First is FamilySymbol,
            f.First is FamilySymbol symbol ? RevitElements.ToRef(symbol.Family) : null,
            f.Count));
    }
}

/// <summary>Handler for <c>list_types</c>.</summary>
public sealed class ListTypesHandler : RevitToolHandler<ListTypesRequest, ListTypesResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public ListTypesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
        _categories = categories;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListTypesTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListTypesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListTypesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ListTypesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseListTypesResult;

    /// <inheritdoc />
    protected override ListTypesResult Execute(ToolCall<ListTypesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);

        // An alias written by the AI in the family name stands for the real name of this project.
        ListTypesRequest request = AliasRehydrator.Rehydrate(toolCall.Request, RequestTypeInfo, toolCall.Egress);
        string? familyName = request.FamilyName;
        long? familyId = request.FamilyId;
        List<ElementType> types = TypeReader.Read(toolCall.Document.Document, _categories, request.Category)
            .Where(t => familyName is null || string.Equals(t.FamilyName, familyName, StringComparison.OrdinalIgnoreCase))
            .Where(t => familyId is null || (t is FamilySymbol symbol && RevitElements.ToInt64(symbol.Family.Id) == familyId))
            .OrderBy(t => TypeReader.CategoryKey(t.Category), StringComparer.Ordinal)
            .ThenBy(t => t.FamilyName, StringComparer.Ordinal)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ThenBy(t => RevitElements.ToInt64(t.Id))
            .ToList();

        // The category of each type is sent once, in a dictionary of the page, and referenced by id.
        var categories = new Dictionary<string, CategoryRef>();
        Page<TypeInfo> page = Paginator.Paginate(types, window, t =>
        {
            long? categoryId = null;
            if (t.Category is { } category)
            {
                categoryId = RevitElements.ToInt64(category.Id);
                string key = categoryId.Value.ToString(CultureInfo.InvariantCulture);
                if (!categories.ContainsKey(key))
                {
                    categories[key] = CategoryCatalog.ToRef(category, _text);
                }
            }

            return new TypeInfo(
                new CompactElementRef(RevitElements.ToInt64(t.Id)),
                _text.Create(t.Name, DataClass.Technical),
                _text.Create(t.FamilyName, DataClass.Technical),
                categoryId);
        });
        return new ListTypesResult(page.Items, page.TotalCount, page.NextCursor, categories);
    }
}
