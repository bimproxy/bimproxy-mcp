// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Styles;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Validates the operations of <c>manage_fill_patterns</c> against the model without changing it.</summary>
internal sealed class FillPatternPlanner
{
    /// <summary>Outcome of a created pattern.</summary>
    public const string Created = "created";

    /// <summary>Outcome of a changed pattern.</summary>
    public const string Updated = "updated";

    /// <summary>Outcome of a deleted pattern.</summary>
    public const string Deleted = "deleted";

    private readonly Document _document;
    private readonly List<State> _patterns = [];
    private Dictionary<long, FillPatternUsage>? _usage;

    private FillPatternPlanner(Document document)
    {
        _document = document;
        foreach ((FillPatternElement element, FillPattern pattern) in FillPatternSupport.ReadAll(document))
        {
            _patterns.Add(new State(_patterns.Count, RevitElements.ToInt64(element.Id), pattern.Name, pattern.Target, pattern.IsSolidFill));
        }
    }

    /// <summary>Validates a request.</summary>
    public static IReadOnlyList<PlannedOperation> Plan(Document document, ManageFillPatternsRequest request)
    {
        if (request.Operations is not { Count: > 0 } operations || operations.Count > FillPatternTools.MaxOperations)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'operations' must hold 1 to 50 operations.", "Split a larger change into several calls.");
        }

        var planner = new FillPatternPlanner(document);
        var planned = new List<PlannedOperation>(operations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            planned.Add(planner.PlanOne(i, operations[i]));
        }

        return planned;
    }

    private static BimproxyException Fail(int index, string op, string reason, string message, string hint) =>
        new(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): {2}", index, op, message),
            hint + " Nothing was changed.",
            ErrorDetails.Technical(("operationIndex", index.ToString(CultureInfo.InvariantCulture)), ("reason", reason)));

    private static string CheckedName(int index, string op, string? name, string argument)
    {
        try
        {
            return FillPatternRules.ValidateName(name, argument);
        }
        catch (BimproxyException ex)
        {
            throw Fail(index, op, "invalid_name", ex.Message, ex.Hint ?? "Give the pattern a plain name.");
        }
    }

    private static void RejectUnused(int index, string op, params (string Argument, bool Present)[] arguments)
    {
        string? first = arguments.FirstOrDefault(a => a.Present).Argument;
        if (first is not null)
        {
            throw Fail(index, op, "unused_argument", "'" + first + "' does not apply to this operation.", "Remove it, or use the operation it belongs to.");
        }
    }

    private PlannedOperation PlanOne(int index, FillPatternOperation operation)
    {
        switch (operation.Op)
        {
            case FillPatternOperations.Create:
                return PlanCreate(index, operation);
            case FillPatternOperations.Update:
                return PlanUpdate(index, operation);
            case FillPatternOperations.Rename:
            case FillPatternOperations.Duplicate:
                return PlanRename(index, operation);
            case FillPatternOperations.Delete:
                return PlanDelete(index, operation);
            default:
                throw Fail(index, operation.Op ?? string.Empty, "unknown_operation", "'op' is not supported.", "Use create, duplicate, rename, update or delete.");
        }
    }

    private static (IReadOnlyList<FillGridSpec>? Grids, bool Given) ParseLines(int index, FillPatternOperation operation)
    {
        bool hatch = operation.Angle is not null || operation.Spacing is not null || operation.Spacing2 is not null;
        if (hatch && operation.Grids is not null)
        {
            throw Fail(index, operation.Op, "conflicting_arguments", "pass either 'angle' and 'spacing' or 'grids', not both.", "Use 'grids' for a custom pattern.");
        }

        try
        {
            if (hatch)
            {
                if (operation.Angle is null || operation.Spacing is null)
                {
                    throw Fail(index, operation.Op, "invalid_value", "a hatch needs both 'angle' and 'spacing'.", "For example {\"angle\": 45, \"spacing\": 0.003}.");
                }

                return (FillPatternRules.FromHatch(operation.Angle.Value, operation.Spacing.Value, operation.Spacing2), true);
            }

            return operation.Grids is null ? (null, false) : (FillPatternRules.ValidateGrids(operation.Grids), true);
        }
        catch (BimproxyException ex) when (!ex.Message.StartsWith("Operation ", StringComparison.Ordinal))
        {
            throw Fail(index, operation.Op, "invalid_value", ex.Message, ex.Hint ?? "Check the values.");
        }
    }

    private static FillPatternHostOrientation? ParseOrientation(int index, FillPatternOperation operation, FillPatternTarget target)
    {
        if (operation.Orientation is null)
        {
            return null;
        }

        if (target == FillPatternTarget.Model)
        {
            throw Fail(index, operation.Op, "unused_argument", "'orientation' applies to drafting patterns only.", "Remove it for a model pattern.");
        }

        return FillPatternSupport.ParseOrientation(operation.Orientation);
    }

    private State? Find(FillPatternTarget target, string name) =>
        _patterns.FirstOrDefault(p => !p.IsDeleted && p.Target == target && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private State Resolve(int index, FillPatternOperation operation)
    {
        State? state;
        if (operation.Id is { } id)
        {
            state = _patterns.FirstOrDefault(p => !p.IsDeleted && p.Id == id);
        }
        else
        {
            if (operation.Name is null || operation.Target is null)
            {
                throw Fail(index, operation.Op, "invalid_value", "name the pattern with 'id', or with 'name' and 'target'.", "Call list_fill_patterns to find patterns.");
            }

            state = Find(FillPatternSupport.ParseTarget(operation.Target), CheckedName(index, operation.Op, operation.Name, "name"));
        }

        return state ?? throw Fail(index, operation.Op, "not_found", "no fill pattern matches.", "Call list_fill_patterns to find patterns.");
    }

    private static void RequireEditable(int index, string op, State state)
    {
        if (state.IsSolid)
        {
            throw Fail(index, op, "not_allowed", "the solid fill is built in and cannot be changed.", "Create a pattern, or pick another one.");
        }
    }

    private PlannedOperation PlanCreate(int index, FillPatternOperation operation)
    {
        string op = operation.Op;
        RejectUnused(index, op, ("id", operation.Id is not null), ("newName", operation.NewName is not null), ("replaceWith", operation.ReplaceWith is not null));
        string name = CheckedName(index, op, operation.Name, "name");
        if (operation.Target is null)
        {
            throw Fail(index, op, "invalid_value", "'target' is required: 'drafting' or 'model'.", "A drafting pattern is sized on paper, a model pattern in the model.");
        }

        FillPatternTarget target = FillPatternSupport.ParseTarget(operation.Target);
        FillPatternHostOrientation? orientation = ParseOrientation(index, operation, target);
        (IReadOnlyList<FillGridSpec>? grids, _) = ParseLines(index, operation);
        if (grids is null)
        {
            throw Fail(index, op, "invalid_value", "a pattern needs lines: 'angle' and 'spacing', or 'grids'.", "For example {\"angle\": 45, \"spacing\": 0.003}.");
        }

        string ifExists = operation.IfExists ?? LineStyleIfExists.Error;
        if (ifExists is not (LineStyleIfExists.Error or LineStyleIfExists.Update))
        {
            throw Fail(index, op, "invalid_value", "'ifExists' must be 'error' or 'update'.", "Use 'error' (default) or 'update'.");
        }

        State? existing = Find(target, name);
        if (existing is not null)
        {
            if (ifExists != LineStyleIfExists.Update)
            {
                throw Fail(index, op, "already_exists", "a pattern already has this name in this target.", "Choose another name, or pass ifExists: 'update'.");
            }

            RequireEditable(index, op, existing);
            return new PlannedOperation(index, op, existing.Name, existing.Target, Updated) { StateKey = existing.Key, PatternId = existing.Id, Grids = grids, Orientation = orientation };
        }

        var added = new State(_patterns.Count, null, name, target, false);
        _patterns.Add(added);
        return new PlannedOperation(index, op, name, target, Created) { StateKey = added.Key, Grids = grids, Orientation = orientation ?? FillPatternHostOrientation.ToView };
    }

    private PlannedOperation PlanUpdate(int index, FillPatternOperation operation)
    {
        string op = operation.Op;
        RejectUnused(index, op, ("newName", operation.NewName is not null), ("replaceWith", operation.ReplaceWith is not null), ("ifExists", operation.IfExists is not null));
        State state = Resolve(index, operation);
        RequireEditable(index, op, state);
        FillPatternHostOrientation? orientation = ParseOrientation(index, operation, state.Target);
        (IReadOnlyList<FillGridSpec>? grids, _) = ParseLines(index, operation);
        if (grids is null && orientation is null)
        {
            throw Fail(index, op, "nothing_to_change", "nothing to change.", "Pass 'angle' and 'spacing', 'grids' or 'orientation'.");
        }

        return new PlannedOperation(index, op, state.Name, state.Target, Updated) { StateKey = state.Key, PatternId = state.Id, Grids = grids, Orientation = orientation };
    }

    private PlannedOperation PlanRename(int index, FillPatternOperation operation)
    {
        string op = operation.Op;
        bool duplicate = op == FillPatternOperations.Duplicate;
        RejectUnused(
            index,
            op,
            ("orientation", operation.Orientation is not null),
            ("angle", operation.Angle is not null),
            ("spacing", operation.Spacing is not null),
            ("spacing2", operation.Spacing2 is not null),
            ("grids", operation.Grids is not null),
            ("ifExists", operation.IfExists is not null),
            ("replaceWith", operation.ReplaceWith is not null));
        State state = Resolve(index, operation);
        RequireEditable(index, op, state);
        string newName = CheckedName(index, op, operation.NewName, "newName");
        State? clash = Find(state.Target, newName);
        if (clash is not null && (duplicate || clash != state))
        {
            throw Fail(index, op, "already_exists", "a pattern already has the new name in this target.", "Choose another 'newName'.");
        }

        if (duplicate)
        {
            var copy = new State(_patterns.Count, null, newName, state.Target, false);
            _patterns.Add(copy);
            return new PlannedOperation(index, op, newName, state.Target, Created) { StateKey = copy.Key, SourceKey = state.Key, SourceId = state.Id };
        }

        string before = state.Name;
        state.Name = newName;
        return new PlannedOperation(index, op, before, state.Target, Updated) { StateKey = state.Key, PatternId = state.Id, NewName = newName };
    }

    private PlannedOperation PlanDelete(int index, FillPatternOperation operation)
    {
        string op = operation.Op;
        RejectUnused(
            index,
            op,
            ("newName", operation.NewName is not null),
            ("orientation", operation.Orientation is not null),
            ("angle", operation.Angle is not null),
            ("spacing", operation.Spacing is not null),
            ("spacing2", operation.Spacing2 is not null),
            ("grids", operation.Grids is not null),
            ("ifExists", operation.IfExists is not null));
        State state = Resolve(index, operation);
        RequireEditable(index, op, state);
        _usage ??= FillPatternSupport.CountUsage(_document);
        FillPatternUsage own = state.Id is { } id && _usage.TryGetValue(id, out FillPatternUsage? found) ? found : new FillPatternUsage(0, 0);
        int users = own.Materials + own.FilledRegionTypes + state.Moved;

        State? replacement = null;
        if (operation.ReplaceWith is not null)
        {
            string replaceName = CheckedName(index, op, operation.ReplaceWith, "replaceWith");
            replacement = Find(state.Target, replaceName);
            if (replacement is null || replacement == state)
            {
                throw Fail(index, op, "not_found", "'replaceWith' must name another pattern of the same target.", "Call list_fill_patterns to find patterns.");
            }
        }

        if (users > 0 && replacement is null)
        {
            throw Fail(
                index,
                op,
                "in_use",
                string.Format(CultureInfo.InvariantCulture, "the pattern is used by {0} material(s) and {1} filled region type(s).", own.Materials, own.FilledRegionTypes),
                "Pass 'replaceWith' (another pattern of the same target) to move them first.");
        }

        if (replacement is not null)
        {
            replacement.Moved += users;
        }

        state.IsDeleted = true;
        return new PlannedOperation(index, op, state.Name, state.Target, Deleted) { StateKey = state.Key, PatternId = state.Id, ReplaceKey = replacement?.Key, ReplaceId = replacement?.Id, ReplaceWith = replacement?.Name, MovedUsers = replacement is null ? 0 : users };
    }

    /// <summary>One validated operation, with the values ready to apply.</summary>
    public sealed record PlannedOperation(int Index, string Op, string Name, FillPatternTarget Target, string Outcome)
    {
        /// <summary>Gets the id of the pattern the operation applies to, or null for a pattern created earlier in the request.</summary>
        public long? PatternId { get; init; }

        /// <summary>Gets the key of the pattern in the plan: stable while the request renames and creates patterns.</summary>
        public int StateKey { get; init; }

        /// <summary>Gets the key of the pattern a duplicate copies.</summary>
        public int SourceKey { get; init; }

        /// <summary>Gets the id of the pattern a duplicate copies, or null for one created earlier in the request.</summary>
        public long? SourceId { get; init; }

        /// <summary>Gets the key of the pattern that takes over the users (delete).</summary>
        public int? ReplaceKey { get; init; }

        /// <summary>Gets the id of the pattern that takes over the users, or null for one created earlier in the request.</summary>
        public long? ReplaceId { get; init; }

        /// <summary>Gets the new name (rename).</summary>
        public string? NewName { get; init; }

        /// <summary>Gets the lines, or null to keep them.</summary>
        public IReadOnlyList<FillGridSpec>? Grids { get; init; }

        /// <summary>Gets the orientation, or null to keep it.</summary>
        public FillPatternHostOrientation? Orientation { get; init; }

        /// <summary>Gets the pattern that takes over the users (delete).</summary>
        public string? ReplaceWith { get; init; }

        /// <summary>Gets the number of users moved to the replacement.</summary>
        public int MovedUsers { get; init; }
    }

    private sealed class State(int key, long? id, string name, FillPatternTarget target, bool isSolid)
    {
        public int Key { get; } = key;

        public long? Id { get; } = id;

        public string Name { get; set; } = name;

        public FillPatternTarget Target { get; } = target;

        public bool IsSolid { get; } = isSolid;

        public bool IsDeleted { get; set; }

        public int Moved { get; set; }
    }
}
