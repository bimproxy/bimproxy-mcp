// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>tag_elements</c> (annotation, Write): default or chosen tags, room and area tags.</summary>
public sealed class TagElementsHandler : RevitWriteHandler<TagElementsRequest, TagElementsResult>
{
    private const int MaxTargets = 500;
    private const int MaxCategories = 10;

    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    public TagElementsHandler(ToolHandlerServices services, CategoryCatalog categories)
        : base(services)
    {
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnnotationTools.TagElements;

    /// <inheritdoc />
    protected override JsonTypeInfo<TagElementsRequest> RequestTypeInfo => ContractsJsonContext.Default.TagElementsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<TagElementsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultTagElementsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<TagElementsRequest> context)
    {
        Resolved resolved = Resolve(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: resolved.ToTag.Count,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Tag {0} element(s) ({1} already tagged).", resolved.ToTag.Count, resolved.Already.Values.Sum()));
    }

    /// <inheritdoc />
    protected override TagElementsResult Apply(WriteContext<TagElementsRequest> context)
    {
        Document document = context.Document.Document;
        Resolved resolved = Resolve(document, context.Request);
        View view = resolved.View;
        bool leader = context.Request.Leader ?? false;
        TagOptions options = resolved.Options;

        List<(Element Tag, string Category)> tags = resolved.ToTag.Count == 0 ? [] : context.Transaction("BIMproxy: tag elements", () =>
        {
            var created = new List<(Element Tag, string Category)>(resolved.ToTag.Count);
            Exception? lastFailure = null;
            foreach ((Element element, string category) in resolved.ToTag)
            {
                XYZ point = CentreOf(element, view);
                try
                {
                    created.Add((CreateTag(document, view, element, point, leader, resolved.TagTypeId, options), category));
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.InvalidOperationException or Autodesk.Revit.Exceptions.ArgumentException)
                {
                    lastFailure = ex;
                    context.Warn(
                        "tag_skipped",
                        string.Format(CultureInfo.InvariantCulture, "Element {0} was not tagged (no tag family loaded for its category, a tag type that does not suit it, or it cannot be tagged in this view).", RevitElements.ToInt64(element.Id)));
                }
            }

            if (created.Count == 0 && lastFailure is not null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit could not tag any element (no tag family loaded for the category, a tag type that does not suit it, or the elements cannot be tagged in this view).",
                    "Load a tag family for this category in Revit, check 'tagTypeId', or tag in a plan view where the element is visible (areas need an area plan).",
                    lastFailure);
            }

            return created;
        });

        foreach ((Element tag, _) in tags)
        {
            context.RecordCreated(tag);
        }

        var byCategory = new List<TagCategoryCount>(resolved.Categories.Count);
        foreach (string category in resolved.Categories)
        {
            byCategory.Add(new TagCategoryCount(
                category,
                tags.Count(t => t.Category == category),
                resolved.Already.TryGetValue(category, out int already) ? already : 0));
        }

        return new TagElementsResult(tags.Select(t => RevitElements.ToRef(t.Tag)).ToList(), tags.Count, resolved.Already.Values.Sum(), byCategory);
    }

    private static Element CreateTag(Document document, View view, Element element, XYZ point, bool leader, ElementId? tagTypeId, TagOptions options)
    {
        switch (element)
        {
            case Room or Area when options.Material:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Rooms and areas have no material tags.", "Use 'tagBy': 'category' for rooms and areas.");
            case Room room:
                return ChangeType(document, document.Create.NewRoomTag(new LinkElementId(room.Id), new UV(point.X, point.Y), view.Id), tagTypeId);
            case Area area when view is ViewPlan areaPlan:
                return ChangeType(document, document.Create.NewAreaTag(areaPlan, area, new UV(point.X, point.Y)), tagTypeId);
            case Area:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Areas are tagged in area plans only.", "Pass the id of an area plan from list_views.");
            default:
                var reference = new Reference(element);
                IndependentTag tag = tagTypeId is { } symbolId
                    ? IndependentTag.Create(document, symbolId, view.Id, reference, leader, options.Orientation, point)
                    : IndependentTag.Create(document, view.Id, reference, leader, options.Material ? TagMode.TM_ADDBY_MATERIAL : TagMode.TM_ADDBY_CATEGORY, options.Orientation, point);
                if (leader && (options.FreeEnd || options.Material))
                {
                    // Material tags only take a free end; it stays where the tag was placed.
                    tag.LeaderEndCondition = LeaderEndCondition.Free;
                    tag.SetLeaderEnd(reference, point);
                }

                if (options.HeadOffset is { } offset)
                {
                    tag.TagHeadPosition += offset;
                }

                return tag;
        }
    }

    private static TagOptions ParseOptions(TagElementsRequest request, View view)
    {
        TagOrientation orientation = request.Orientation switch
        {
            null or "horizontal" => TagOrientation.Horizontal,
            "vertical" => TagOrientation.Vertical,
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "'orientation' must be 'horizontal' or 'vertical'.", "Remove it for horizontal tags."),
        };
        bool free = request.LeaderEnd switch
        {
            null or "attached" => false,
            "free" => true,
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "'leaderEnd' must be 'attached' or 'free'.", "Remove it for an attached end."),
        };
        bool material = request.TagBy switch
        {
            null or "category" => false,
            "material" => true,
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "'tagBy' must be 'category' or 'material'.", "Remove it to tag by category."),
        };
        if (free && request.Leader != true)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'leaderEnd' needs 'leader': true.", "Pass leader: true, or remove 'leaderEnd'.");
        }

        XYZ? offset = null;
        if (request.Offset is { } o)
        {
            if (double.IsNaN(o.X) || double.IsInfinity(o.X) || double.IsNaN(o.Y) || double.IsInfinity(o.Y))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'offset' must be a finite [dx, dy] in metres.", "For example [1.0, 0.5].");
            }

            offset = (view.RightDirection * RevitUnits.ToFeet(o.X)) + (view.UpDirection * Geometry.RevitUnits.ToFeet(o.Y));
        }

        return new TagOptions(orientation, material, free, offset);
    }

    private static Element ChangeType(Document document, Element tag, ElementId? tagTypeId)
    {
        if (tagTypeId is null)
        {
            return tag;
        }

        ElementId changed = tag.ChangeTypeId(tagTypeId);
        return document.GetElement(changed) ?? tag;
    }

    private Resolved Resolve(Document document, TagElementsRequest request)
    {
        View view = AnnotationSupport.ResolveTaggableView(document, request.ViewId);

        bool byIds = request.Ids is { Count: > 0 };
        bool byCategory = !string.IsNullOrWhiteSpace(request.Category);
        bool byCategories = request.Categories is { Count: > 0 };
        if ((byIds ? 1 : 0) + (byCategory ? 1 : 0) + (byCategories ? 1 : 0) != 1)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Pass exactly one of 'ids', 'category' or 'categories'.",
                "For example {\"viewId\": 123, \"categories\": [\"OST_Rooms\", \"OST_Doors\"]}.");
        }

        var targets = new List<Element>();
        if (byIds)
        {
            targets.AddRange(request.Ids!.Distinct().Select(id => document.GetElement(new ElementId(id))
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "An id does not correspond to an element of this document.", "Check the ids with query_elements.", ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))))));
        }
        else
        {
            List<string> names = byCategory ? [request.Category!] : request.Categories!.ToList();
            if (names.Count > MaxCategories)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "At most 10 categories per call.", "Split the request in several calls.");
            }

            var seen = new HashSet<BuiltInCategory>();
            foreach (string name in names)
            {
                BuiltInCategory category = _categories.ResolveOrThrow(name);
                if (seen.Add(category))
                {
                    targets.AddRange(AnnotationSupport.ElementsInView(document, view, category));
                }
            }
        }

        if (targets.Count > MaxTargets)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "At most {0} elements per call.", MaxTargets),
                "Pass explicit 'ids' in several calls.");
        }

        TagOptions options = ParseOptions(request, view);
        HashSet<long> tagged = AnnotationSupport.TaggedInView(document, view, options.Material);
        var categories = new List<string>();
        var already = new Dictionary<string, int>(StringComparer.Ordinal);
        var toTag = new List<(Element Element, string Category)>();
        foreach (Element element in targets)
        {
            string category = AnnotationSupport.CategoryName(element);
            if (!categories.Contains(category))
            {
                categories.Add(category);
            }

            if (tagged.Contains(RevitElements.ToInt64(element.Id)))
            {
                already[category] = (already.TryGetValue(category, out int count) ? count : 0) + 1;
            }
            else
            {
                toTag.Add((element, category));
            }
        }

        ElementId? tagTypeId = ResolveTagType(document, request.TagTypeId, toTag.Select(t => t.Category).Distinct());
        return new Resolved(view, toTag, already, categories, tagTypeId, options);
    }

    private static ElementId? ResolveTagType(Document document, long? tagTypeId, IEnumerable<string> categories)
    {
        if (tagTypeId is null)
        {
            return null;
        }

        if (tagTypeId <= 0 || document.GetElement(new ElementId(tagTypeId.Value)) is not FamilySymbol { Category: { } tagCategory } symbol)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'tagTypeId' is not a tag type of this document.",
                "Call list_types with the tag category (for example OST_KeynoteTags or OST_DoorTags) to find a tag type id.");
        }

        string tagCategoryName = tagCategory.BuiltInCategory.ToString();
        foreach (string category in categories)
        {
            if (!AnnotationRules.IsTagCategoryFor(category, tagCategoryName))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'tagTypeId' does not suit the category being tagged.",
                    "Use a tag type of the category's own tag category (for example OST_DoorTags for doors), or a keynote tag type (OST_KeynoteTags).",
                    ErrorDetails.Technical(("category", category), ("tagCategory", tagCategoryName)));
            }
        }

        return symbol.Id;
    }

    private static XYZ CentreOf(Element element, View view)
    {
        if (element is Room or Area && element.Location is LocationPoint labelPoint)
        {
            return labelPoint.Point;
        }

        BoundingBoxXYZ? box = element.get_BoundingBox(view) ?? element.get_BoundingBox(null);
        if (box is not null)
        {
            return (box.Min + box.Max) * 0.5;
        }

        return element.Location is LocationPoint point ? point.Point : XYZ.Zero;
    }

    private sealed record Resolved(
        View View,
        List<(Element Element, string Category)> ToTag,
        Dictionary<string, int> Already,
        List<string> Categories,
        ElementId? TagTypeId,
        TagOptions Options);

    private sealed record TagOptions(TagOrientation Orientation, bool Material, bool FreeEnd, XYZ? HeadOffset);
}
