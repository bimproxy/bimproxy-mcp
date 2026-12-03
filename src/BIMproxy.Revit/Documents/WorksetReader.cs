// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools.Documents;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// Shared reader for user worksets, used by <c>list_worksets</c> and <c>get_model_overview</c>. Main thread only.
/// </summary>
internal static class WorksetReader
{
    /// <summary>Collects all user worksets of a workshared document sorted by name (ordinal), then workset id.</summary>
    /// <param name="document">The workshared document.</param>
    /// <returns>Sorted user worksets.</returns>
    public static List<Workset> ReadSortedUserWorksets(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return ReadUserWorksets(document)
            .OrderBy(workset => workset.Name, StringComparer.Ordinal)
            .ThenBy(workset => workset.Id.IntegerValue)
            .ToList();
    }

    /// <summary>Returns the compact worksharing summary for <c>get_model_overview</c>.</summary>
    /// <param name="document">The project document.</param>
    /// <returns><c>notWorkshared</c>, or <c>workshared</c> with open and closed user workset counts.</returns>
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
