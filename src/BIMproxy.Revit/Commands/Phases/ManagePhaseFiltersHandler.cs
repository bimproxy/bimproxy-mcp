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
using BIMproxy.Contracts.Tools.Phases;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Phases;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Phases;

/// <summary>Handler for <c>manage_phase_filters</c> (architecture, Write): creates, renames and sets presentations.</summary>
public sealed class ManagePhaseFiltersHandler : RevitWriteHandler<ManagePhaseFiltersRequest, ManagePhaseFiltersResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManagePhaseFiltersHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManagePhaseFiltersTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManagePhaseFiltersRequest> RequestTypeInfo => ContractsJsonContext.Default.ManagePhaseFiltersRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManagePhaseFiltersResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManagePhaseFiltersResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManagePhaseFiltersRequest> context)
    {
        IReadOnlyList<PlannedPhaseFilterOperation> planned = PlanAll(context.Document.Document, context.Request);
        int created = planned.Count(p => p.Outcome == PhaseFilterPlanner.Created);
        int updated = planned.Count(p => p.Outcome == PhaseFilterPlanner.Updated);
        return new WritePlan(
            created,
            updated,
            0,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Phase filters: {0} operation(s), {1} created, {2} changed.", planned.Count, created, updated));
    }

    /// <inheritdoc />
    protected override ManagePhaseFiltersResult Apply(WriteContext<ManagePhaseFiltersRequest> context)
    {
        Document document = context.Document.Document;
        IReadOnlyList<PlannedPhaseFilterOperation> planned = PlanAll(document, context.Request);
        var results = new List<PhaseFilterOperationResult>(planned.Count);

        if (context.IsDryRun)
        {
            // A dry run opens no transaction: it reports the validated plan.
            results.AddRange(planned.Select(p => Result(p, PhaseFilterSupport.Find(document, p.Name) is { } existing && p.Outcome != PhaseFilterPlanner.Created ? RevitElements.ToRef(existing) : null)));
            return Summary(results);
        }

        var createdIds = new HashSet<long>();
        context.Transaction("BIMproxy: manage phase filters", () =>
        {
            foreach (PlannedPhaseFilterOperation operation in planned)
            {
                try
                {
                    results.Add(ApplyOne(context, document, operation, createdIds));
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw RevitError(ErrorCodes.InvalidArguments, operation, ex, "Revit refused it", "Check the names: they must be unique and valid.");
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw RevitError(ErrorCodes.RevitFailure, operation, ex, "Revit could not do it", "The document may be in a state Revit does not allow for this change.");
                }
            }
        });

        return Summary(results);
    }

    private static IReadOnlyList<PlannedPhaseFilterOperation> PlanAll(Document document, ManagePhaseFiltersRequest request) =>
        PhaseFilterPlanner.Plan(
            request.Operations,
            PhaseFilterSupport.ReadFilters(document).Select(f => new PhaseFilterState(f.Name, PhaseFilterSupport.ReadPresentation(f))));

    private static ManagePhaseFiltersResult Summary(List<PhaseFilterOperationResult> results) =>
        new(
            results,
            results.Count(r => r.Outcome == PhaseFilterPlanner.Created),
            results.Count(r => r.Outcome == PhaseFilterPlanner.Updated));

    // The Revit exception type and message are model-independent text that tells what Revit objected to.
    private static BimproxyException RevitError(string code, PlannedPhaseFilterOperation operation, Exception ex, string what, string hint) =>
        new(
            code,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): {2} ({3}).", operation.Index, operation.Op, what, ex.GetType().Name),
            hint + " Nothing was changed.",
            ErrorDetails.Technical(
                ("operationIndex", operation.Index.ToString(CultureInfo.InvariantCulture)),
                ("revitException", ex.GetType().FullName ?? ex.GetType().Name),
                ("revitMessage", RevitMessage.Of(ex))));

    private PhaseFilterOperationResult Result(PlannedPhaseFilterOperation operation, ElementRef? element) =>
        new(operation.Index, operation.Op, _text.Create(operation.FinalName, DataClass.Technical), operation.Outcome, element);

    private PhaseFilterOperationResult ApplyOne(WriteContext<ManagePhaseFiltersRequest> context, Document document, PlannedPhaseFilterOperation operation, HashSet<long> createdIds)
    {
        if (operation.Outcome == PhaseFilterPlanner.Created)
        {
            PhaseFilter created = PhaseFilter.Create(document, operation.Name);
            context.RecordCreated(created);
            _ = createdIds.Add(RevitElements.ToInt64(created.Id));
            PhaseFilterSupport.SetPresentation(created, operation.Changes);
            return Result(operation, RevitElements.ToRef(created));
        }

        PhaseFilter filter = PhaseFilterSupport.Find(document, operation.Name)
            ?? throw new BimproxyException(
                ErrorCodes.RevitFailure,
                string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): the phase filter is not in the document any more.", operation.Index, operation.Op),
                "Retry the request. Nothing was changed.");
        if (operation.Outcome == PhaseFilterPlanner.Unchanged)
        {
            return Result(operation, RevitElements.ToRef(filter));
        }

        long id = RevitElements.ToInt64(filter.Id);

        // A filter created by this call is deleted as a whole on undo: its values need no inverse.
        bool own = createdIds.Contains(id);
        if (!own)
        {
            context.EnsureEditable(filter);
        }

        if (operation.Changes.Any(c => c is not null))
        {
            string[] before = PhaseFilterSupport.ReadPresentation(filter);
            if (!own)
            {
                context.RecordUndoOperation(new UndoOperation(id, filter.UniqueId, UndoOperationKind.RestorePhaseFilter, StringValue: PhaseFilterPlanner.Encode(before)));
            }

            PhaseFilterSupport.SetPresentation(filter, operation.Changes);
            for (int i = 0; i < before.Length; i++)
            {
                if (operation.Changes[i] is { } after)
                {
                    context.RecordChange(id, "presentation." + PhaseFilterPlanner.Statuses[i], Text(before[i]), Text(after));
                }
            }
        }

        if (operation.NewName is { } newName)
        {
            string beforeName = filter.Name;
            if (!own)
            {
                context.RecordUndoElementName(filter);
            }

            filter.Name = newName;
            context.RecordChange(id, "name", Text(beforeName), Text(newName));
        }

        context.RecordModified(filter);
        return Result(operation, RevitElements.ToRef(filter));
    }

    private ParameterData Text(string value) => ParameterData.FromText(_text.Create(value, DataClass.Technical));
}
