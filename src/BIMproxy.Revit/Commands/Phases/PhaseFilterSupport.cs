// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools.Phases;
using BIMproxy.Core.Phases;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Phases;

/// <summary>Reads and writes the presentation of phase filters. Main thread only.</summary>
internal static class PhaseFilterSupport
{
    // Same order as PhaseFilterPlanner.Statuses.
    private static readonly ElementOnPhaseStatus[] Statuses =
        [ElementOnPhaseStatus.New, ElementOnPhaseStatus.Existing, ElementOnPhaseStatus.Demolished, ElementOnPhaseStatus.Temporary];

    /// <summary>Reads every phase filter of <paramref name="document"/>, by id.</summary>
    public static List<PhaseFilter> ReadFilters(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return [.. collector.OfClass(typeof(PhaseFilter)).Cast<PhaseFilter>().OrderBy(f => RevitElements.ToInt64(f.Id))];
    }

    /// <summary>Finds a phase filter by name, ignoring case as the planner does.</summary>
    public static PhaseFilter? Find(Document document, string name) =>
        ReadFilters(document).FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads the presentation of each phase status, in <see cref="PhaseFilterPlanner.Statuses"/> order.</summary>
    public static string[] ReadPresentation(PhaseFilter filter) =>
        [.. Statuses.Select(status => ToName(filter.GetPhaseStatusPresentation(status)))];

    /// <summary>Sets the statuses whose value is not null, in <see cref="PhaseFilterPlanner.Statuses"/> order.</summary>
    public static void SetPresentation(PhaseFilter filter, IReadOnlyList<string?> values)
    {
        for (int i = 0; i < Statuses.Length; i++)
        {
            if (values[i] is { } value)
            {
                filter.SetPhaseStatusPresentation(Statuses[i], FromName(value));
            }
        }
    }

    /// <summary>Applies one inverse operation of kind <see cref="UndoOperationKind.RestorePhaseFilter"/>.</summary>
    public static void Undo(Element element, UndoOperation op)
    {
        if (element is PhaseFilter filter && PhaseFilterPlanner.Decode(op.StringValue) is { } presentation)
        {
            SetPresentation(filter, [.. presentation]);
        }
    }

    /// <summary>Contract value of a presentation.</summary>
    public static string ToName(PhaseStatusPresentation presentation) => presentation switch
    {
        PhaseStatusPresentation.ShowByCategory => PhaseStatusPresentations.ByCategory,
        PhaseStatusPresentation.ShowOverriden => PhaseStatusPresentations.Overridden,
        _ => PhaseStatusPresentations.NotDisplayed,
    };

    private static PhaseStatusPresentation FromName(string name) => name switch
    {
        PhaseStatusPresentations.ByCategory => PhaseStatusPresentation.ShowByCategory,
        PhaseStatusPresentations.Overridden => PhaseStatusPresentation.ShowOverriden,
        _ => PhaseStatusPresentation.DontShow,
    };
}
