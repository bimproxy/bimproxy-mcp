// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Worksets;
using BIMproxy.Core.Content;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Worksets;

/// <summary><c>manage_worksets</c> (coordination, Write): creates or renames a user workset.</summary>
public sealed class ManageWorksetsHandler : RevitWriteHandler<ManageWorksetsRequest, ManageWorksetsResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageWorksetsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManageWorksetsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageWorksetsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageWorksetsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageWorksetsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageWorksetsResult;

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => false;

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageWorksetsRequest> context, WriteChangeSnapshot changes) =>
        // A workset is not an element: undo_action has nothing to restore it from.
        context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun)
            : UndoAvailability.Unavailable("a workset created or renamed is restored with Ctrl+Z in Revit");

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageWorksetsRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return prepared.Workset is null
            ? new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create a user workset.")
            : new WritePlan(0, 1, 0, DeletedElementKinds.None, "Rename a user workset.");
    }

    /// <inheritdoc />
    protected override ManageWorksetsResult Apply(WriteContext<ManageWorksetsRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        string name = prepared.Plan.Name;

        if (prepared.Workset is not { } existing)
        {
            Workset created = context.Transaction("BIMproxy: create workset", () => Guard(() => Workset.Create(document, name)));
            return Result(prepared.Plan.Operation, created, null);
        }

        string previous = existing.Name;
        if (!string.Equals(previous, name, StringComparison.Ordinal))
        {
            context.Transaction("BIMproxy: rename workset", () => Guard(() =>
            {
                WorksetTable.RenameWorkset(document, existing.Id, name);
                return true;
            }));
        }

        Workset renamed = document.GetWorksetTable().GetWorkset(existing.Id);
        return Result(prepared.Plan.Operation, renamed, previous);
    }

    private static T Guard<T>(Func<T> change)
    {
        try
        {
            return change();
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the workset name.",
                "Choose another name: unique among the worksets, without { } [ ] | ; < > ? ` ~.",
                ex);
        }
    }

    private static Prepared Prepare(Document document, ManageWorksetsRequest request)
    {
        ManageWorksetsPlan plan = WorksetRules.CheckManageWorksets(request);
        if (!document.IsWorkshared)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The model is not workshared: it has no worksets.",
                "Enable worksharing in Revit first (Collaborate > Worksets); BIMproxy does not enable it.");
        }

        if (plan.WorksetId is not { } id)
        {
            RequireUniqueName(document, plan.Name);
            return new Prepared(plan, null);
        }

        Workset workset = WorksetReader.FindUserWorkset(document, id)
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "This workset is not a user workset of this model.", "Call list_worksets and use the 'id' of a user workset.");

        if (!string.IsNullOrEmpty(workset.Owner) && !string.Equals(workset.Owner, document.Application.Username, StringComparison.OrdinalIgnoreCase))
        {
            throw WorksetRules.OwnedByOther(workset.Owner);
        }

        if (!string.Equals(workset.Name, plan.Name, StringComparison.Ordinal))
        {
            RequireUniqueName(document, plan.Name);
        }

        return new Prepared(plan, workset);
    }

    private static void RequireUniqueName(Document document, string name)
    {
        if (!WorksetTable.IsWorksetNameUnique(document, name))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A workset with this name already exists.", "Choose another name, or call list_worksets (allKinds: true) to see the names in use.");
        }
    }

    private ManageWorksetsResult Result(string operation, Workset workset, string? previous) =>
        new(
            operation,
            workset.Id.IntegerValue,
            workset.UniqueId.ToString(),
            _text.Create(workset.Name, DataClass.Technical),
            previous is null ? null : _text.Create(previous, DataClass.Technical));

    private sealed record Prepared(ManageWorksetsPlan Plan, Workset? Workset);
}
