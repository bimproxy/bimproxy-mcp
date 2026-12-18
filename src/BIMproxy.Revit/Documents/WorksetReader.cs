// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Worksets;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// Shared reader for worksets, used by <c>list_worksets</c>, <c>get_model_overview</c> and the workset writes. Main thread only.
/// </summary>
internal static class WorksetReader
{
    /// <summary>
    /// Collects the user worksets (or every workset when <paramref name="allKinds"/>) of a workshared document sorted by name
    /// (ordinal), then workset id.
    /// </summary>
    public static List<Workset> ReadSortedWorksets(Document document, bool allKinds)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        IList<Workset> worksets;
        if (allKinds)
        {
            using var collector = new FilteredWorksetCollector(document);
            worksets = collector.ToWorksets();
        }
        else
        {
            worksets = ReadUserWorksets(document);
        }

        return worksets
            .OrderBy(workset => workset.Name, StringComparer.Ordinal)
            .ThenBy(workset => workset.Id.IntegerValue)
            .ToList();
    }

    /// <summary>Gets the user workset with this id, or null.</summary>
    public static Workset? FindUserWorkset(Document document, int worksetId) =>
        ReadUserWorksets(document).FirstOrDefault(workset => workset.Id.IntegerValue == worksetId);

    /// <summary>Gets the <c>kind</c> value of a workset.</summary>
    public static string KindName(WorksetKind kind) => kind switch
    {
        WorksetKind.UserWorkset => WorksetKinds.User,
        WorksetKind.FamilyWorkset => WorksetKinds.Family,
        WorksetKind.ViewWorkset => WorksetKinds.View,
        WorksetKind.StandardWorkset => WorksetKinds.Standard,
        _ => WorksetKinds.Other,
    };

    /// <summary>Returns the compact worksharing summary for <c>get_model_overview</c>.</summary>
    public static OverviewWorksharing ReadSummary(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (!document.IsWorkshared)
        {
            return new OverviewWorksharing(OverviewWorksharingStatus.NotWorkshared);
        }

        int open = 0;
        int closed = 0;
        foreach (Workset workset in ReadUserWorksets(document))
        {
            if (workset.IsOpen)
            {
                open++;
            }
            else
            {
                closed++;
            }
        }

        return new OverviewWorksharing(OverviewWorksharingStatus.Workshared, open, closed);
    }

    private static IList<Workset> ReadUserWorksets(Document document)
    {
        using var collector = new FilteredWorksetCollector(document);
        return collector.OfKind(WorksetKind.UserWorkset).ToWorksets();
    }
}
