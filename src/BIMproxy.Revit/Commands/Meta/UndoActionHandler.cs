// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Meta;

/// <summary>
/// <c>undo_action</c> (core, Write): undoes a committed BIMproxy write action using its recorded inverse operations
/// inside one <c>TransactionGroup</c> named <c>BIMproxy: undo #&lt;callId&gt;</c>, or every pending write of the AI (<c>scope: "pending"</c>) in one group named <c>BIMproxy: undo pending #&lt;call id&gt;</c>.
/// </summary>
public sealed class UndoActionHandler : RevitWriteHandler<UndoActionRequest, UndoActionResult>
{
    /// <summary>Undo unavailable reason for <c>undo_action</c> itself.</summary>
    public const string UndoOfUndoReason = "use Ctrl+Z or Ctrl+Y in Revit to reverse an undo";

    private readonly UndoApplier _applier;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="applier">Inverse-operation undo applier.</param>
    public UndoActionHandler(ToolHandlerServices services, UndoApplier applier)
        : base(services)
    {
        _applier = applier ?? throw new ArgumentNullException(nameof(applier));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => UndoActionTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<UndoActionRequest> RequestTypeInfo => ContractsJsonContext.Default.UndoActionRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<UndoActionResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultUndoActionResult;

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => false;

    /// <inheritdoc />
    protected override bool UsesCumulativeThresholds => false;

    /// <inheritdoc />
    protected override string GetTransactionGroupName(WriteContext<UndoActionRequest> context) =>
        string.Equals(context.Request.Scope, UndoScopes.Pending, StringComparison.Ordinal)
            ? UndoEntryRules.UndoPendingPrefix + context.CallId
            : UndoEntryRules.UndoPrefix + context.Request.CallId;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<UndoActionRequest> context)
    {
        CheckArguments(context.Request);
        if (IsPending(context.Request))
        {
            return PlanPending(context);
        }

        UndoRecord record = _applier.ValidateOrThrow(context.Document, context.Request.CallId!);

        // What the dependency graph says would go with the created elements is only an estimate (it also lists elements that
        // Revit does not delete, such as the internals of a loaded family): the refusal of an undo that would take other
        // elements with it is decided in Apply, on what Revit itself reports it would delete (UndoApplier.ApplyInverse).
        // The thresholds see the elements the action created on their own: the parts that go with them (runs and railings
        // of a stairs, tags, crop regions) are not what the user is asked about.
        (int deleteCount, _, int independentCount) = UndoApplier.CountCascade(context.Document.Document, record);
        int modifyCount = record.Operations.Count;
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            "Undo {0} (#{1}): delete {2} created element(s), restore {3} value(s).",
            record.Tool,
            record.CallId,
            deleteCount,
            modifyCount);

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: modifyCount,
            DeleteCount: independentCount,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override UndoActionResult Apply(WriteContext<UndoActionRequest> context)
    {
        CheckArguments(context.Request);
        if (IsPending(context.Request))
        {
            // Every record is validated before anything changes; a failure while replaying leaves the method and the pipeline
            // rolls the whole group back: all or nothing.
            IReadOnlyList<UndoRecord> records = _applier.ValidatePendingOrThrow(context.Document);
            (int deletedAll, int restoredAll) = _applier.ApplyInversePending(context, records);
            return new UndoActionResult(null, null, deletedAll, restoredAll, records.Count);
        }

        UndoRecord record = _applier.ValidateOrThrow(context.Document, context.Request.CallId!);
        (int deletedCount, int restoredCount) = _applier.ApplyInverse(context, record);
        return new UndoActionResult(record.CallId, record.Tool, deletedCount, restoredCount);
    }

    /// <inheritdoc />
    protected override void OnCommitted(WriteContext<UndoActionRequest> context)
    {
        // The model was restored. When the record cannot be marked (already marked by a concurrent undo, or gone from the store)
        // the caller is told, so that nobody undoes it a second time on the strength of the record.
        bool marked = IsPending(context.Request)
            ? _applier.MarkPendingUndone(context.Document.Id, context.CallId)
            : _applier.MarkUndone(context.Request.CallId!, context.CallId);
        if (!marked)
        {
            context.Warn(
                "undo_record_not_marked",
                "The undo was applied, but its record could not be marked as undone (it was already marked or is no longer stored).");
        }
    }

    private static bool IsPending(UndoActionRequest request) =>
        string.Equals(request.Scope, UndoScopes.Pending, StringComparison.Ordinal);

    private static void CheckArguments(UndoActionRequest request)
    {
        string? problem = request.Validate();
        if (problem is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                problem,
                "Pass the 'callId' of one action (data.undo.callId), or scope \"pending\" to undo everything the user has not kept.");
        }
    }

    private WritePlan PlanPending(WriteContext<UndoActionRequest> context)
    {
        IReadOnlyList<UndoRecord> records = _applier.ValidatePendingOrThrow(context.Document);
        int deleteCount = 0;
        int independentCount = 0;
        int modifyCount = 0;
        foreach (UndoRecord record in records)
        {
            (int total, _, int independent) = UndoApplier.CountCascade(context.Document.Document, record);
            deleteCount += total;
            independentCount += independent;
            modifyCount += record.Operations.Count;
        }

        string summary = string.Format(
            CultureInfo.InvariantCulture,
            "Undo {0} pending action(s): delete {1} created element(s), restore {2} value(s).",
            records.Count,
            deleteCount,
            modifyCount);

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: modifyCount,
            DeleteCount: independentCount,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<UndoActionRequest> context, WriteChangeSnapshot changes) =>
        context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun)
            : UndoAvailability.Unavailable(UndoOfUndoReason);
}
