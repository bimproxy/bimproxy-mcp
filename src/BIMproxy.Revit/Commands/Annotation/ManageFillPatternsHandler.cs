// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>manage_fill_patterns</c> (annotation, Write): creates, changes and deletes fill patterns.</summary>
public sealed class ManageFillPatternsHandler : RevitWriteHandler<ManageFillPatternsRequest, ManageFillPatternsResult>
{
    private const double Tolerance = 1e-5;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageFillPatternsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => FillPatternTools.ManageFillPatterns;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageFillPatternsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageFillPatternsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageFillPatternsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageFillPatternsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageFillPatternsRequest> context)
    {
        IReadOnlyList<FillPatternPlanner.PlannedOperation> planned = FillPatternPlanner.Plan(context.Document.Document, context.Request);
        int created = planned.Count(p => p.Outcome == FillPatternPlanner.Created);
        int updated = planned.Count(p => p.Outcome == FillPatternPlanner.Updated) + planned.Sum(p => p.MovedUsers);
        int deleted = planned.Count(p => p.Outcome == FillPatternPlanner.Deleted);
        return new WritePlan(
            created,
            updated,
            deleted,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Fill patterns: {0} operation(s), {1} created, {2} changed, {3} deleted.", planned.Count, created, updated, deleted),
            AlwaysConfirm: deleted > 0);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageFillPatternsRequest> context, WriteChangeSnapshot changes) =>
        !context.IsDryRun && context.Request.Operations.Any(o => o.Op == FillPatternOperations.Delete)
            ? UndoAvailability.Unavailable(DeleteElementsHandler.DeletionsUndoReason)
            : base.BuildUndoHook(context, changes);

    /// <inheritdoc />
    protected override ManageFillPatternsResult Apply(WriteContext<ManageFillPatternsRequest> context)
    {
        Document document = context.Document.Document;
        IReadOnlyList<FillPatternPlanner.PlannedOperation> planned = FillPatternPlanner.Plan(document, context.Request);
        var results = new List<FillPatternOperationResult>(planned.Count);

        if (context.IsDryRun)
        {
            results.AddRange(planned.Select(p => Result(p, null)));
            return Summary(results, []);
        }

        var elements = new Dictionary<int, FillPatternElement>();
        var touched = new List<(int Key, FillPatternPlanner.PlannedOperation Operation)>();
        context.Transaction("BIMproxy: manage fill patterns", () =>
        {
            foreach (FillPatternPlanner.PlannedOperation operation in planned)
            {
                try
                {
                    results.Add(ApplyOne(context, document, operation, elements));
                    if (operation.Outcome != FillPatternPlanner.Deleted)
                    {
                        touched.Add((operation.StateKey, operation));
                    }
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw Refused(operation, ex, ErrorCodes.InvalidArguments, "Revit refused it", "Check the values: Revit limits the spacing and the density of a pattern. Nothing was changed.");
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw Refused(operation, ex, ErrorCodes.RevitFailure, "Revit could not do it", "The document may be in a state Revit does not allow for this change. Nothing was changed.");
                }
            }
        });

        // What Revit holds now, read again: a value it did not apply is reported.
        var patterns = new List<FillPatternInfo>();
        foreach (int key in touched.Select(t => t.Key).Distinct())
        {
            if (!elements.TryGetValue(key, out FillPatternElement? element) || !element.IsValidObject)
            {
                continue;
            }

            FillPattern pattern = element.GetFillPattern();
            patterns.Add(FillPatternSupport.ToInfo(element, pattern, includeGrids: true, null, _text));
            foreach (FillPatternPlanner.PlannedOperation operation in touched.Where(t => t.Key == key).Select(t => t.Operation))
            {
                if (operation.Grids is { } wanted && !Matches(wanted, FillPatternSupport.ReadGrids(pattern)))
                {
                    context.Warn(
                        "value_not_applied",
                        string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): Revit holds other lines than asked for pattern {2}.", operation.Index, operation.Op, RevitElements.ToInt64(element.Id)));
                }
            }
        }

        return Summary(results, patterns);
    }

    private static bool Matches(IReadOnlyList<Contracts.Tools.Annotation.FillGridSpec> wanted, List<Contracts.Tools.Annotation.FillGridSpec> actual)
    {
        if (wanted.Count != actual.Count)
        {
            return false;
        }

        for (int i = 0; i < wanted.Count; i++)
        {
            // A line at 45 degrees is the same line at 225.
            double turn = Math.Abs(wanted[i].Angle - actual[i].Angle) % 180;
            if (Math.Abs(wanted[i].Offset - actual[i].Offset) > Tolerance || Math.Min(turn, 180 - turn) > Tolerance)
            {
                return false;
            }
        }

        return true;
    }

    private static ManageFillPatternsResult Summary(List<FillPatternOperationResult> results, IReadOnlyList<FillPatternInfo> patterns) =>
        new(
            results,
            results.Count(r => r.Outcome == FillPatternPlanner.Created),
            results.Count(r => r.Outcome == FillPatternPlanner.Updated),
            results.Count(r => r.Outcome == FillPatternPlanner.Deleted),
            patterns);

    private static BimproxyException Refused(FillPatternPlanner.PlannedOperation operation, Exception ex, string code, string what, string hint) =>
        new(
            code,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): {2} ({3}).", operation.Index, operation.Op, what, ex.GetType().Name),
            hint,
            ErrorDetails.Technical(
                ("operationIndex", operation.Index.ToString(CultureInfo.InvariantCulture)),
                ("revitException", ex.GetType().FullName ?? ex.GetType().Name),
                ("revitMessage", RevitMessage.Of(ex))));

    private static BimproxyException Missing(FillPatternPlanner.PlannedOperation operation) =>
        new(
            ErrorCodes.RevitFailure,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): the pattern is not in the document any more.", operation.Index, operation.Op),
            "Retry the request. Nothing was changed.");

    private FillPatternOperationResult Result(FillPatternPlanner.PlannedOperation operation, FillPatternElement? element) =>
        new(
            operation.Index,
            operation.Op,
            _text.Create(operation.NewName ?? operation.Name, DataClass.Technical),
            operation.Outcome,
            operation.Outcome == FillPatternPlanner.Deleted || element is null ? null : RevitElements.ToRef(element),
            operation.MovedUsers);

    private static FillPatternElement Get(Document document, FillPatternPlanner.PlannedOperation operation, int key, long? id, Dictionary<int, FillPatternElement> elements)
    {
        if (elements.TryGetValue(key, out FillPatternElement? known))
        {
            return known;
        }

        FillPatternElement element = (id is { } value ? document.GetElement(new ElementId(value)) as FillPatternElement : null) ?? throw Missing(operation);
        elements[key] = element;
        return element;
    }

    private FillPatternOperationResult ApplyOne(
        WriteContext<ManageFillPatternsRequest> context,
        Document document,
        FillPatternPlanner.PlannedOperation operation,
        Dictionary<int, FillPatternElement> elements)
    {
        switch (operation.Op)
        {
            case FillPatternOperations.Create when operation.PatternId is null:
                FillPatternElement created = FillPatternElement.Create(
                    document,
                    FillPatternSupport.Build(operation.Name, operation.Target, operation.Orientation ?? FillPatternHostOrientation.ToView, operation.Grids!));
                elements[operation.StateKey] = created;
                context.RecordCreated(created);
                return Result(operation, created);

            case FillPatternOperations.Duplicate:
                FillPatternElement source = Get(document, operation, operation.SourceKey, operation.SourceId, elements);
                FillPatternElement copy = FillPatternElement.Create(document, FillPatternSupport.Copy(source.GetFillPattern(), operation.Name));
                elements[operation.StateKey] = copy;
                context.RecordCreated(copy);
                return Result(operation, copy);

            case FillPatternOperations.Rename:
                FillPatternElement renamed = Get(document, operation, operation.StateKey, operation.PatternId, elements);
                string before = renamed.Name;
                context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(renamed.Id), renamed.UniqueId, UndoOperationKind.RestoreFillPattern, ParameterKey: FillPatternSupport.KeyName, StringValue: before));
                renamed.Name = operation.NewName!;
                context.RecordModified(renamed);
                context.RecordChange(RevitElements.ToInt64(renamed.Id), "name", Text(before), Text(operation.NewName!));
                return Result(operation, renamed);

            case FillPatternOperations.Delete:
                FillPatternElement doomed = Get(document, operation, operation.StateKey, operation.PatternId, elements);
                int moved = 0;
                if (operation.ReplaceKey is { } replaceKey)
                {
                    FillPatternElement replacement = Get(document, operation, replaceKey, operation.ReplaceId, elements);
                    moved = FillPatternSupport.MoveUsers(document, doomed.Id, replacement.Id);
                }

                _ = document.Delete(doomed.Id);
                _ = elements.Remove(operation.StateKey);
                return Result(operation with { MovedUsers = moved }, null);

            default:
                // update, or create with ifExists 'update' on an existing pattern
                FillPatternElement target = Get(document, operation, operation.StateKey, operation.PatternId, elements);
                FillPattern current = target.GetFillPattern();
                context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(target.Id), target.UniqueId, UndoOperationKind.RestoreFillPattern, ParameterKey: FillPatternSupport.KeyDefinition, StringValue: FillPatternSupport.Encode(current)));
                FillPattern replacementPattern = operation.Grids is null
                    ? FillPatternSupport.Copy(current, current.Name, operation.Orientation)
                    : FillPatternSupport.Build(current.Name, current.Target, operation.Orientation ?? current.HostOrientation, operation.Grids);
                target.SetFillPattern(replacementPattern);
                context.RecordModified(target);
                return Result(operation, target);
        }
    }

    private ParameterData? Text(string? value) =>
        value is null ? null : ParameterData.FromText(_text.Create(value, DataClass.Technical));
}
