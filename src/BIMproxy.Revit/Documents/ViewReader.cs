// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Documents;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// Shared reader for <see cref="View"/> and <see cref="ViewSheet"/> elements, used by <c>list_views</c>,
/// <c>list_sheets</c>, and <c>get_model_overview</c>. Main thread only.
/// </summary>
internal static class ViewReader
{
    private static readonly HashSet<ViewType> ExcludedTypes =
    [
        ViewType.ProjectBrowser,
        ViewType.SystemBrowser,
        ViewType.Internal,
        ViewType.Undefined,
        ViewType.DrawingSheet,
    ];

    /// <summary>Gets the map of supported <c>ViewType</c> names (case-insensitive) to enum values.</summary>
    public static IReadOnlyDictionary<string, ViewType> AllowedViewTypes { get; } = GetAllViewTypes()
        .Where(type => !ExcludedTypes.Contains(type))
        .Distinct()
        .ToDictionary(type => type.ToString(), type => type, StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets a sorted comma-separated list of valid <c>ViewType</c> names for error hints.</summary>
    public static string ValidViewTypesList { get; } = string.Join(
        ", ",
        AllowedViewTypes.Keys.OrderBy(name => name, StringComparer.Ordinal));

    /// <summary>Collects supported views of <paramref name="document"/>, optionally including templates and filtering by type.</summary>
    /// <param name="document">The document.</param>
    /// <param name="includeTemplates">Whether to include view templates.</param>
    /// <param name="requestedType">Optional single <c>ViewType</c> filter.</param>
    /// <returns>Matching views.</returns>
    public static List<View> ReadSupportedViews(Document document, bool includeTemplates, ViewType? requestedType = null)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(View))
            .Cast<View>()
            .Where(view => !ExcludedTypes.Contains(view.ViewType))
            .Where(view => includeTemplates || !view.IsTemplate)
            .Where(view => requestedType is null || view.ViewType == requestedType.Value)
            .ToList();
    }

    /// <summary>Counts non-template supported views grouped by <see cref="OverviewViewKind"/> for <c>get_model_overview</c>.</summary>
    /// <param name="document">The project document.</param>
    /// <returns>Aggregated view counts by kind.</returns>
    public static OverviewViews CountViewsByKind(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return ModelOverviewAssembler.SummarizeViews(
            ReadSupportedViews(document, includeTemplates: false).Select(view => Classify(view.ViewType)));
    }

    /// <summary>Maps a Revit <c>ViewType</c> to its compact <see cref="OverviewViewKind"/> bucket.</summary>
    /// <param name="viewType">The Revit view type.</param>
    /// <returns>The overview view kind bucket.</returns>
    public static OverviewViewKind Classify(ViewType viewType) => viewType switch
    {
        ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.AreaPlan or ViewType.EngineeringPlan => OverviewViewKind.Plans,
        ViewType.Section => OverviewViewKind.Sections,
        ViewType.Elevation => OverviewViewKind.Elevations,
        ViewType.ThreeD => OverviewViewKind.ThreeD,
        ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule => OverviewViewKind.Schedules,
        ViewType.DraftingView => OverviewViewKind.Drafting,
        ViewType.Legend => OverviewViewKind.Legends,
        _ => OverviewViewKind.Other,
    };

    /// <summary>Collects all drawing sheets in <paramref name="document"/>.</summary>
    /// <param name="document">The document.</param>
    /// <returns>All <see cref="ViewSheet"/> elements.</returns>
    public static List<ViewSheet> ReadSheets(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
    }

    /// <summary>Counts drawing sheets in <paramref name="document"/> using a quick filter without expanding elements.</summary>
    /// <param name="document">The document.</param>
    /// <returns>Total sheet count.</returns>
    public static int CountSheets(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(ViewSheet)).GetElementCount();
    }

    private static ViewType[] GetAllViewTypes() => EnumValues.All<ViewType>();
}
