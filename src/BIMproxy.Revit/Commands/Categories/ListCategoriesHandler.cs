// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Categories;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Categories;

/// <summary>
/// <c>list_categories</c>: lists built-in categories of a Revit document (or resolves one by id or localized name),
/// ordered by stable built-in id, paginated, with optional quick element-existence check.
/// </summary>
public sealed class ListCategoriesHandler : RevitToolHandler<ListCategoriesRequest, Page<CategoryInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Language-independent category catalog.</param>
    public ListCategoriesHandler(
        ToolHandlerServices services,
        Paginator paginator,
        ModelTextFactory text,
        CategoryCatalog categories)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
        _categories = categories;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListCategoriesTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListCategoriesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListCategoriesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<CategoryInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageCategoryInfo;

    /// <inheritdoc />
    protected override Page<CategoryInfo> Execute(ToolCall<ListCategoriesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        string? requestedKind = ParseKind(toolCall.Request.Kind);
        Document doc = toolCall.Document.Document;

        List<CategoryRow> rows = !string.IsNullOrWhiteSpace(toolCall.Request.Category)
            ? ResolveSingleCategory(doc, toolCall.Request.Category!, requestedKind)
            : CollectDocumentCategories(doc, requestedKind);

        bool includeCounts = toolCall.Request.IncludeCounts;
        return Paginator.Paginate(rows, window, row =>
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            bool? hasElements = includeCounts ? CategoryCatalog.CountInstances(doc, row.BuiltIn) > 0 : null;
            return new CategoryInfo(
                CategoryCatalog.ToRef(row.Category, _text),
                row.Kind,
                hasElements);
        });
    }

    private List<CategoryRow> ResolveSingleCategory(Document doc, string categoryQuery, string? requestedKind)
    {
        BuiltInCategory builtIn = _categories.ResolveOrThrow(categoryQuery);
        Category? category = Category.GetCategory(doc, builtIn);
        if (category is null)
        {
            return new List<CategoryRow>();
        }

        string? kind = MapKind(category.CategoryType);
        if (kind is null)
        {
            return new List<CategoryRow>();
        }

        if (requestedKind is not null && !string.Equals(kind, requestedKind, StringComparison.Ordinal))
        {
            return new List<CategoryRow>();
        }

        return new List<CategoryRow> { new(builtIn, builtIn.ToString(), category, kind) };
    }

    private static List<CategoryRow> CollectDocumentCategories(Document doc, string? requestedKind)
    {
        var rows = new List<CategoryRow>();
        var seen = new HashSet<BuiltInCategory>();

        foreach (Category category in doc.Settings.Categories)
        {
            BuiltInCategory builtIn = category.BuiltInCategory;
            if (builtIn == BuiltInCategory.INVALID || !seen.Add(builtIn))
            {
                continue;
            }

            string? kind = MapKind(category.CategoryType);
            if (kind is null)
            {
                continue;
            }

            if (requestedKind is not null)
            {
                if (!string.Equals(kind, requestedKind, StringComparison.Ordinal))
                {
                    continue;
                }
            }
            else if (string.Equals(kind, CategoryKinds.Internal, StringComparison.Ordinal))
            {
                continue;
            }

            rows.Add(new CategoryRow(builtIn, builtIn.ToString(), category, kind));
        }

        rows.Sort((a, b) => string.CompareOrdinal(a.BuiltInId, b.BuiltInId));
        return rows;
    }

    private static string? ParseKind(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        string trimmed = raw.Trim();
        if (string.Equals(trimmed, CategoryKinds.Model, StringComparison.OrdinalIgnoreCase))
        {
            return CategoryKinds.Model;
        }

        if (string.Equals(trimmed, CategoryKinds.Annotation, StringComparison.OrdinalIgnoreCase))
        {
            return CategoryKinds.Annotation;
        }

        if (string.Equals(trimmed, CategoryKinds.Analytical, StringComparison.OrdinalIgnoreCase))
        {
            return CategoryKinds.Analytical;
        }

        if (string.Equals(trimmed, CategoryKinds.Internal, StringComparison.OrdinalIgnoreCase))
        {
            return CategoryKinds.Internal;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Invalid category kind filter.",
            "Use one of: 'model', 'annotation', 'analytical', 'internal' (or omit 'kind').",
            ErrorDetails.Technical(("kind", raw)));
    }

    private static string? MapKind(CategoryType type) => type switch
    {
        CategoryType.Model => CategoryKinds.Model,
        CategoryType.Annotation => CategoryKinds.Annotation,
        CategoryType.AnalyticalModel => CategoryKinds.Analytical,
        CategoryType.Internal => CategoryKinds.Internal,
        _ => null,
    };

    private sealed record CategoryRow(BuiltInCategory BuiltIn, string BuiltInId, Category Category, string Kind);
}
