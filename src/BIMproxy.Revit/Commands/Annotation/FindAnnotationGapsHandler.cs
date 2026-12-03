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
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>find_annotation_gaps</c> (qa, Read): elements of a view without tag or dimension.</summary>
public sealed class FindAnnotationGapsHandler : RevitToolHandler<FindAnnotationGapsRequest, FindAnnotationGapsResult>
{
    private const string Untagged = "untagged";
    private const string Undimensioned = "undimensioned";
    private const string Both = "both";
    private const int MaxCategories = 10;

    private static readonly BuiltInCategory[] DefaultCategories = [BuiltInCategory.OST_Rooms, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows];

    private static readonly BuiltInCategory[] DimensionedCategories =
    [
        BuiltInCategory.OST_Walls,
        BuiltInCategory.OST_Grids,
        BuiltInCategory.OST_Doors,
        BuiltInCategory.OST_Windows,
        BuiltInCategory.OST_SWallRectOpening,
    ];

    private readonly Paginator _paginator;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="categories">Category resolver.</param>
    public FindAnnotationGapsHandler(ToolHandlerServices services, Paginator paginator, CategoryCatalog categories)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnnotationQualityTools.FindAnnotationGaps;

    /// <inheritdoc />
    protected override JsonTypeInfo<FindAnnotationGapsRequest> RequestTypeInfo => ContractsJsonContext.Default.FindAnnotationGapsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<FindAnnotationGapsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseFindAnnotationGapsResult;

    /// <inheritdoc />
    protected override FindAnnotationGapsResult Execute(ToolCall<FindAnnotationGapsRequest> toolCall)
    {
        FindAnnotationGapsRequest request = toolCall.Request;
        PageWindow window = _paginator.GetWindow(request);
        Document document = toolCall.Document.Document;
        View view = AnnotationSupport.ResolveTaggableView(document, request.ViewId);

        string check = request.Check ?? Both;
        if (check is not (Untagged or Undimensioned or Both))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'check' is not supported.", "Use untagged, undimensioned or both.");
        }

        var gaps = new List<AnnotationGap>();
        int untagged = 0;
        int undimensioned = 0;
        if (check is Untagged or Both)
        {
            List<AnnotationGap> found = FindUntagged(document, view, request.Categories);
            untagged = found.Count;
            gaps.AddRange(found);
        }

        if (check is Undimensioned or Both)
        {
            List<AnnotationGap> found = FindUndimensioned(document, view);
            undimensioned = found.Count;
            gaps.AddRange(found);
        }

        Page<AnnotationGap> page = Paginator.Paginate(gaps, window, gap => gap);
        List<GapCategoryCount> byCategory = gaps
            .GroupBy(g => (g.Gap, g.Category))
            .Select(group => new GapCategoryCount(group.Key.Gap, group.Key.Category, group.Count()))
            .ToList();
        return new FindAnnotationGapsResult(untagged, undimensioned, byCategory, page.Items, page.NextCursor);
    }

    private List<AnnotationGap> FindUntagged(Document document, View view, IReadOnlyList<string>? names)
    {
        IEnumerable<BuiltInCategory> categories = DefaultCategories;
        if (names is { Count: > 0 })
        {
            if (names.Count > MaxCategories)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "At most 10 categories per call.", "Split the check in several calls.");
            }

            categories = names.Select(_categories.ResolveOrThrow).Distinct().ToList();
        }

        HashSet<long> tagged = AnnotationSupport.TaggedInView(document, view);
        var gaps = new List<AnnotationGap>();
        foreach (BuiltInCategory category in categories)
        {
            foreach (Element element in AnnotationSupport.ElementsInView(document, view, category))
            {
                if (!tagged.Contains(RevitElements.ToInt64(element.Id)))
                {
                    gaps.Add(new AnnotationGap(RevitElements.ToRef(element), Untagged, category.ToString()));
                }
            }
        }

        return gaps;
    }

    private static List<AnnotationGap> FindUndimensioned(Document document, View view)
    {
        var referenced = new HashSet<long>();
        using (var dimensions = new FilteredElementCollector(document, view.Id))
        {
            foreach (Dimension dimension in dimensions.OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (dimension.References is not { } references)
                {
                    continue;
                }

                foreach (Reference reference in references)
                {
                    _ = referenced.Add(RevitElements.ToInt64(reference.ElementId));
                }
            }
        }

        var gaps = new List<AnnotationGap>();
        foreach (BuiltInCategory category in DimensionedCategories)
        {
            foreach (Element element in AnnotationSupport.ElementsInView(document, view, category))
            {
                if (element is Opening { Host: not Wall { Location: LocationCurve { Curve: Line } } })
                {
                    // Only openings of straight walls can be dimensioned by create_dimension: do not report what cannot be fixed.
                    continue;
                }

                if (!referenced.Contains(RevitElements.ToInt64(element.Id)))
                {
                    gaps.Add(new AnnotationGap(RevitElements.ToRef(element), Undimensioned, category.ToString()));
                }
            }
        }

        return gaps;
    }
}
