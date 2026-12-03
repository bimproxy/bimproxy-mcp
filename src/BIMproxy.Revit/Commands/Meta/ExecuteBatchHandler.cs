// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Meta;

/// <summary>
/// <c>execute_batch</c> (core, Write): executes 1 to 100 Write or Destructive operations atomically inside one
/// assimilated <c>TransactionGroup</c> (<c>BIMproxy: execute_batch #&lt;callId&gt;</c>), supporting
/// <c>$&lt;step&gt;.&lt;path&gt;</c> references, batch-wide policy thresholds, dry run, one audit entry,
/// one idempotency key, and one undo record.
/// </summary>
public sealed class ExecuteBatchHandler : RevitWriteHandler<ExecuteBatchRequest, ExecuteBatchResult>
{
    private readonly BatchRunner _runner;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="runner">Batch runner orchestrating Plan and Apply across write handlers.</param>
    public ExecuteBatchHandler(ToolHandlerServices services, BatchRunner runner)
        : base(services)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ExecuteBatchTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ExecuteBatchRequest> RequestTypeInfo => ContractsJsonContext.Default.ExecuteBatchRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ExecuteBatchResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultExecuteBatchResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    // The handler is a singleton: what one call learns while planning and applying lives on its write context.
    private static BatchState StateOf(WriteContext<ExecuteBatchRequest> context)
    {
        if (context.HandlerState is not BatchState state)
        {
            state = new BatchState();
            context.HandlerState = state;
        }

        return state;
    }

    private sealed class BatchState
    {
        public bool HasDestructiveStep { get; set; }

        public RiskLevel PlanRisk { get; set; } = RiskLevel.Write;

        public string? UndoBlockedReason { get; set; }

        public string? UndoBlockedTool { get; set; }

        public int UndoBlockedStep { get; set; }

        public IReadOnlyList<IBatchPreparedStep>? AppliedSteps { get; set; }
    }

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ExecuteBatchRequest> context)
    {
        BatchState state = StateOf(context);
        state.HasDestructiveStep = false;
        state.PlanRisk = RiskLevel.Write;
        state.AppliedSteps = null;

        BatchPlanOutcome outcome = _runner.PlanBatch(context);
        state.HasDestructiveStep = outcome.HasDestructiveStep;
        state.PlanRisk = outcome.EffectiveRisk;
        return outcome.Plan;
    }

    /// <inheritdoc />
    protected override PolicyDecision PolicyHook(WriteContext<ExecuteBatchRequest> context, WritePlan plan)
    {
        // The batch takes the highest effective risk of its steps (each step's own policy hook, so a file overwrite counts).
        RiskLevel planRisk = StateOf(context).PlanRisk;
        RiskLevel effectiveDeclaredRisk = planRisk > Descriptor.Risk ? planRisk : Descriptor.Risk;
        return EvaluatePolicy(context, plan, effectiveDeclaredRisk);
    }

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecordFor(WriteContext<ExecuteBatchRequest> context)
    {
        string? blockedReason = StateOf(context).UndoBlockedReason;
        return blockedReason is null
            || string.Equals(blockedReason, UndoUnavailableReasons.ContainsDeletions, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ExecuteBatchRequest> context, WriteChangeSnapshot changes)
    {
        BatchState state = StateOf(context);

        // One step that cannot be undone makes the whole batch impossible to undo automatically: undoing the other steps alone
        // would leave the model in a state nobody asked for.
        if (!context.IsDryRun && state.UndoBlockedReason is { } blocked)
        {
            context.Warn(
                "batch_undo_unavailable",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Step {0} ({1}) cannot be undone automatically ({2}), so the batch as a whole cannot: use Ctrl+Z in Revit.",
                    state.UndoBlockedStep,
                    state.UndoBlockedTool,
                    blocked));
            return UndoAvailability.Unavailable(blocked);
        }

        return state.HasDestructiveStep && !context.IsDryRun && changes.Deleted.Count > 0
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.ContainsDeletions)
            : base.BuildUndoHook(context, changes);
    }

    /// <inheritdoc />
    protected override ExecuteBatchResult Apply(WriteContext<ExecuteBatchRequest> context)
    {
        BatchState state = StateOf(context);
        state.AppliedSteps = null;
        state.UndoBlockedReason = null;
        state.UndoBlockedTool = null;
        state.UndoBlockedStep = 0;
        ExecuteBatchResult result = _runner.ApplyBatch(context, out IReadOnlyList<IBatchPreparedStep> appliedSteps);
        state.AppliedSteps = appliedSteps;
        for (int i = 0; i < appliedSteps.Count; i++)
        {
            if (appliedSteps[i].UndoBlockedReason is { } reason)
            {
                state.UndoBlockedReason = reason;
                state.UndoBlockedTool = appliedSteps[i].Descriptor.Name;
                state.UndoBlockedStep = i + 1;
                break;
            }
        }

        // If an element was created, modified, and then deleted within the same batch, drop stale inverse ops
        // targeting elements that no longer exist in the document so undo_action remains consistent.
        Document document = context.Document.Document;
        context.PruneUndoOperations(op =>
            (!string.IsNullOrEmpty(op.UniqueId) && document.GetElement(op.UniqueId) is not null)
            || (op.ElementId > 0 && document.GetElement(new ElementId(op.ElementId)) is not null));

        return result;
    }

    /// <inheritdoc />
    protected override void OnCommitted(WriteContext<ExecuteBatchRequest> context)
    {
        BatchState state = StateOf(context);
        IReadOnlyList<IBatchPreparedStep>? steps = state.AppliedSteps;
        state.AppliedSteps = null;
        if (steps is null)
        {
            return;
        }

        // Every step gets its post-commit step even when another one fails: the failure is a warning, the change is committed.
        foreach (IBatchPreparedStep step in steps)
        {
#pragma warning disable CA1031 // The batch is already committed: a failure of a post-commit step is reported as a warning.
            try
            {
                step.OnCommitted();
            }
            catch (Exception ex)
#pragma warning restore CA1031
            {
                context.Warn(
                    "post_commit_step_failed",
                    "The batch was applied, but a step that follows " + step.Descriptor.Name + " failed (" + ex.GetType().Name + "). Check the model before retrying.");
            }
        }
    }
}
