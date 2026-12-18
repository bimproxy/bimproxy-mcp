// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Phases;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Phases;

/// <summary>A phase filter as the planner sees it: name and presentation in <see cref="PhaseFilterPlanner.Statuses"/> order.</summary>
public sealed record PhaseFilterState(string Name, IReadOnlyList<string> Presentation);

/// <summary>
/// One validated operation of <c>manage_phase_filters</c>. <paramref name="Changes"/> holds, in <see
/// cref="PhaseFilterPlanner.Statuses"/> order, the presentation to set or null for a status that keeps its value;
/// <paramref name="NewName"/> is null when the name does not change.
/// </summary>
public sealed record PlannedPhaseFilterOperation(int Index, string Op, string Name, string? NewName, IReadOnlyList<string?> Changes, string Outcome)
{
    /// <summary>Gets the name of the filter after the operation.</summary>
    public string FinalName => NewName ?? Name;
}

/// <summary>Validates the operations of <c>manage_phase_filters</c> against the phase filters of the model, without Revit.</summary>
public static class PhaseFilterPlanner
{
    /// <summary>Outcome of an operation that creates a phase filter.</summary>
    public const string Created = "created";

    /// <summary>Outcome of an operation that changes a phase filter.</summary>
    public const string Updated = "updated";

    /// <summary>Outcome of an operation that changes nothing.</summary>
    public const string Unchanged = "unchanged";

    /// <summary>Phase statuses a filter presents, in the order of every presentation list.</summary>
    public static IReadOnlyList<string> Statuses { get; } = ["new", "existing", "demolished", "temporary"];

    /// <summary>Presentation Revit gives a new phase filter (<c>PhaseFilter.Create</c>).</summary>
    public static IReadOnlyList<string> CreateDefaults { get; } =
        [PhaseStatusPresentations.ByCategory, PhaseStatusPresentations.Overridden, PhaseStatusPresentations.Overridden, PhaseStatusPresentations.Overridden];

    private static readonly char[] ProhibitedNameCharacters = ['\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~'];

    /// <summary>Validates <paramref name="operations"/> in order against <paramref name="existing"/>.</summary>
    public static IReadOnlyList<PlannedPhaseFilterOperation> Plan(IReadOnlyList<PhaseFilterOperation>? operations, IEnumerable<PhaseFilterState> existing)
    {
        if (existing is null)
        {
            throw new ArgumentNullException(nameof(existing));
        }

        if (operations is not { Count: > 0 } || operations.Count > ManagePhaseFiltersTool.MaxOperations)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'operations' must hold 1 to 50 operations.",
                "Split a larger change into several calls.");
        }

        var filters = new Dictionary<string, PhaseFilterState>(StringComparer.OrdinalIgnoreCase);
        foreach (PhaseFilterState state in existing)
        {
            filters[state.Name] = state;
        }

        var planned = new List<PlannedPhaseFilterOperation>(operations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            planned.Add(PlanOne(i, operations[i], filters));
        }

        return planned;
    }

    /// <summary>Encodes a presentation (one value per status) for an undo record.</summary>
    public static string Encode(IReadOnlyList<string> presentation) => string.Join(",", presentation);

    /// <summary>Decodes a presentation written by <see cref="Encode"/>; null when the text is not one.</summary>
    public static IReadOnlyList<string>? Decode(string? text)
    {
        if (text is null)
        {
            return null;
        }

        string[] values = text.Split(',');
        return values.Length == Statuses.Count && values.All(IsPresentation) ? values : null;
    }

    private static PlannedPhaseFilterOperation PlanOne(int index, PhaseFilterOperation? operation, Dictionary<string, PhaseFilterState> filters)
    {
        if (operation is null)
        {
            throw Fail(index, "?", "missing_operation", "the operation is empty.", "Give 'op' and 'name'.");
        }

        string op = operation.Op;
        if (op is not (PhaseFilterOperations.Create or PhaseFilterOperations.Update))
        {
            throw Fail(index, "?", "invalid_value", "'op' must be 'create' or 'update'.", "Use 'create' or 'update'.");
        }

        string name = ValidName(index, op, operation.Name, "name");
        string?[] requested = ReadPresentation(index, op, operation.Presentation);

        if (op == PhaseFilterOperations.Create)
        {
            if (operation.NewName is not null)
            {
                throw Fail(index, op, "unused_argument", "'newName' does not apply to this operation.", "Create the filter with 'name', or use 'update'.");
            }

            if (filters.ContainsKey(name))
            {
                throw Fail(index, op, "name_in_use", "a phase filter with this name already exists.", "Use 'update' to change it, or pick another name.");
            }

            filters[name] = new PhaseFilterState(name, Merge(CreateDefaults, requested));
            return new PlannedPhaseFilterOperation(index, op, name, null, requested, Created);
        }

        if (!filters.TryGetValue(name, out PhaseFilterState? current))
        {
            throw Fail(index, op, "not_found", "no phase filter has this name.", "Call list_phases with 'includePhaseFilters' to read the names.");
        }

        if (operation.NewName is null && operation.Presentation is null)
        {
            throw Fail(index, op, "nothing_to_change", "'update' needs 'newName' or 'presentation'.", "Pass what should change.");
        }

        string? newName = operation.NewName is null ? null : ValidName(index, op, operation.NewName, "newName");
        if (newName is not null && string.Equals(newName, current.Name, StringComparison.Ordinal))
        {
            newName = null;
        }

        if (newName is not null && filters.TryGetValue(newName, out PhaseFilterState? other) && !ReferenceEquals(other, current))
        {
            throw Fail(index, op, "name_in_use", "'newName' is already the name of another phase filter.", "Pick another name.");
        }

        string?[] changes = requested.Select((value, i) => value is not null && !string.Equals(value, current.Presentation[i], StringComparison.Ordinal) ? value : null).ToArray();
        _ = filters.Remove(current.Name);
        filters[newName ?? current.Name] = new PhaseFilterState(newName ?? current.Name, Merge(current.Presentation, changes));
        string outcome = newName is null && changes.All(c => c is null) ? Unchanged : Updated;
        return new PlannedPhaseFilterOperation(index, op, current.Name, newName, changes, outcome);
    }

    private static string?[] ReadPresentation(int index, string op, PhaseFilterPresentationSpec? spec)
    {
        if (spec is null)
        {
            return new string?[Statuses.Count];
        }

        string?[] values = [spec.New, spec.Existing, spec.Demolished, spec.Temporary];
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is { } value && !IsPresentation(value))
            {
                throw Fail(index, op, "invalid_value", "'presentation." + Statuses[i] + "' must be 'by_category', 'overridden' or 'not_displayed'.", "Use one of these values.");
            }
        }

        if (values.All(v => v is null))
        {
            throw Fail(index, op, "invalid_value", "'presentation' sets no status.", "Give at least one of new, existing, demolished, temporary.");
        }

        return values;
    }

    private static string[] Merge(IReadOnlyList<string> current, string?[] changes) =>
        current.Select((value, i) => changes[i] ?? value).ToArray();

    private static bool IsPresentation(string value) =>
        value is PhaseStatusPresentations.ByCategory or PhaseStatusPresentations.Overridden or PhaseStatusPresentations.NotDisplayed;

    private static string ValidName(int index, string op, string? name, string argument)
    {
        if (string.IsNullOrWhiteSpace(name) || name!.Trim().IndexOfAny(ProhibitedNameCharacters) >= 0)
        {
            throw Fail(
                index,
                op,
                "invalid_name",
                "'" + argument + "' is missing, empty or contains characters prohibited by Revit.",
                "Give a name without the characters \\ : { } [ ] | ; < > ? ` ~.");
        }

        return name.Trim();
    }

    private static BimproxyException Fail(int index, string op, string reason, string message, string hint) =>
        new(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): {2}", index, op, message),
            hint + " Nothing was changed.",
            ErrorDetails.Technical(
                ("operationIndex", index.ToString(CultureInfo.InvariantCulture)),
                ("reason", reason)));
}
