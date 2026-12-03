// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Shared helpers of the annotation tools: views that take tags, tagged elements, elements visible in a view.</summary>
internal static class AnnotationSupport
{
    /// <summary>Resolves a plan, section or elevation view, refusing templates and other view types.</summary>
    /// <param name="document">Document.</param>
    /// <param name="viewId">64-bit view id.</param>
    public static View ResolveTaggableView(Document document, long viewId)
    {
        if (viewId <= 0
            || document.GetElement(new ElementId(viewId)) is not View view
            || view.IsTemplate
            || view is not (ViewPlan or ViewSection))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'viewId' must be a plan, section or elevation view.",
                "Call list_views and pick a FloorPlan, CeilingPlan, Section or Elevation view.");
        }

        return view;
    }

    /// <summary>Returns the built-in id of the category of an element (for example <c>OST_Doors</c>), or <c>unknown</c>.</summary>
    /// <param name="element">The element.</param>
    public static string CategoryName(Element element) =>
        element.Category is { } category && category.BuiltInCategory != BuiltInCategory.INVALID ? category.BuiltInCategory.ToString() : "unknown";

    /// <summary>Lists the elements of a category visible in a view (in a plan, on its own level), without unplaced rooms.</summary>
    /// <param name="document">Document.</param>
    /// <param name="view">The view.</param>
    /// <param name="category">The category.</param>
    public static List<Element> ElementsInView(Document document, View view, BuiltInCategory category)
    {
        using var collector = new FilteredElementCollector(document, view.Id);
        List<Element> targets = collector.OfCategory(category).WhereElementIsNotElementType().ToElements().ToList();

        // A plan also shows elements of other levels (underlay, view range): keep those of its own level.
        if (view is ViewPlan { GenLevel: { } level })
        {
            targets = targets.Where(e => e.LevelId == ElementId.InvalidElementId || e.LevelId == level.Id).ToList();
        }

        return targets.Where(e => e is not (Room or Area) || e.Location is not null).ToList();
    }

    /// <summary>Returns the ids of the elements that have a tag in a view (independent, room and area tags).</summary>
    /// <param name="document">Document.</param>
    /// <param name="view">The view.</param>
    public static HashSet<long> TaggedInView(Document document, View view)
    {
        var tagged = new HashSet<long>();
        using (var tags = new FilteredElementCollector(document, view.Id))
        {
            foreach (IndependentTag tag in tags.OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
            {
                // IndependentTag.GetTaggedLocalElementIds: since Revit 2022.
                foreach (ElementId id in tag.GetTaggedLocalElementIds())
                {
                    _ = tagged.Add(RevitElements.ToInt64(id));
                }
            }
        }

        using (var roomTags = new FilteredElementCollector(document, view.Id))
        {
            foreach (RoomTag tag in roomTags.OfCategory(BuiltInCategory.OST_RoomTags).WhereElementIsNotElementType().OfType<RoomTag>())
            {
                _ = tagged.Add(RevitElements.ToInt64(tag.TaggedLocalRoomId));
            }
        }

        using (var areaTags = new FilteredElementCollector(document, view.Id))
        {
            foreach (AreaTag tag in areaTags.OfCategory(BuiltInCategory.OST_AreaTags).WhereElementIsNotElementType().OfType<AreaTag>())
            {
                if (tag.Area is { } area)
                {
                    _ = tagged.Add(RevitElements.ToInt64(area.Id));
                }
            }
        }

        return tagged;
    }
}
