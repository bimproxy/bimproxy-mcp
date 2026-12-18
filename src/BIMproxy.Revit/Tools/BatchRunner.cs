// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;

namespace BIMproxy.Revit.Tools;

/// <summary>Shared context passed to each <see cref="IBatchWriteStep"/> during batch Plan or Apply.</summary>
internal sealed record BatchHostContext(
    UIApplication Application,
    ResolvedDocument Document,
    List<ToolWarning> Warnings,
    EgressFilter Egress,
    string CallId,
    IWriteContextHost Host,
    bool IsDryRun,
    CallDialogWatch? DialogWatch,
    CancellationToken CancellationToken,
    OwnElementView? Own = null);

/// <summary>Result produced by applying one step inside a batch.</summary>
internal sealed record BatchStepOutcome(
    JsonElement WriteResultJson,
    WriteChangeSnapshot Snapshot);

/// <summary>A write tool handler that can participate as a step inside <c>execute_batch</c>.</summary>
public interface IBatchWriteStep
{
    /// <summary>Gets the descriptor of this write tool.</summary>
    ToolDescriptor Descriptor { get; }

    /// <summary>Parses and alias-rehydrates the step's resolved arguments and returns a prepared step.</summary>
    internal IBatchPreparedStep Prepare(BatchHostContext hostContext, JsonElement resolvedArguments);
}

/// <summary>One parsed and alias-rehydrated batch step ready for <c>Plan</c>, <c>Apply</c>.</summary>
internal interface IBatchPreparedStep
{
    ToolDescriptor Descriptor { get; }

    WritePlan Plan();

    /// <summary>
    /// Gets the risk the policy evaluates for this step (declared risk, raised for example by a file overwrite); call after
    /// <see cref="Plan"/>.
    /// </summary>
    RiskLevel EffectiveRisk(WritePlan plan);

    /// <summary>Gets why this step prevents automatic undo of the whole batch, or null; set by <see cref="Apply"/>.</summary>
    string? UndoBlockedReason { get; }

    BatchStepOutcome Apply(string planSummary);

    void OnCommitted();
}

/// <summary>Aggregated plan outcome returned by <see cref="BatchRunner.PlanBatch"/>.</summary>
public sealed record BatchPlanOutcome(WritePlan Plan, bool HasDestructiveStep, RiskLevel EffectiveRisk = RiskLevel.Write);

/// <summary>Orchestrates <c>execute_batch</c>: validates 1-100 write operations.</summary>
public sealed class BatchRunner
{
    private readonly Dictionary<string, IBatchWriteStep> _steps;
    private readonly Dictionary<string, ToolDescriptor> _catalog;
    private readonly ToolHandlerServices _services;

    /// <summary>Initializes a new instance.</summary>
    public BatchRunner(IEnumerable<IBatchWriteStep> steps, ToolHandlerServices services)
    {
        if (steps is null)
        {
            throw new ArgumentNullException(nameof(steps));
        }

        _services = services ?? throw new ArgumentNullException(nameof(services));
        _steps = steps.ToDictionary(s => s.Descriptor.Name, StringComparer.Ordinal);
        _catalog = ToolCatalog.All.ToDictionary(d => d.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// Validates all operations and executes each step's <c>Plan</c> in order inside a temporary rolled-back
    /// <c>TransactionGroup</c> (applying steps <c>1 .. N-1</c> transiently so later steps see earlier ids),
    /// returning aggregated impact totals for policy evaluation.
    /// </summary>
    /// <remarks>
    /// Cost: steps <c>1 .. N-1</c> run twice (here, rolled back, then for real), so a batch costs nearly twice a sequence of calls.
    /// Every step is applied, not only the steps a later <c>$&lt;step&gt;</c> reference names, on purpose: a later step also validates
    /// against what earlier steps changed (names that became taken, elements that now exist, parameters that now hold a value), and
    /// skipping the others would let the plan accept what the real run refuses.
    /// </remarks>
    /// <param name="context">Outer batch write context.</param>
    /// <returns>Aggregated batch plan and destructive-step indicator.</returns>
    public BatchPlanOutcome PlanBatch(WriteContext<ExecuteBatchRequest> context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        IReadOnlyList<ExecuteBatchOperation> operations = context.Request.Operations;
        _ = BatchReferenceResolver.ValidateOperations(operations, ResolveCatalogDescriptor);

        var resolvedSteps = new List<(int StepNumber, IBatchWriteStep Step, ExecuteBatchOperation Operation)>(operations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            int stepNumber = i + 1;
            ExecuteBatchOperation op = operations[i];
            string toolName = op.Tool.Trim();
            if (!_steps.TryGetValue(toolName, out IBatchWriteStep? stepHandler))
            {
                throw BatchReferenceResolver.WrapStepException(
                    stepNumber,
                    toolName,
                    new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Tool is not supported inside execute_batch.",
                        "Use a Write or Destructive tool registered in BIMproxy."));
            }

            try
            {
                _services.StateGuard.EnsureReady(context.Document, stepHandler.Descriptor);
            }
            catch (BimproxyException ex)
            {
                throw BatchReferenceResolver.WrapStepException(stepNumber, toolName, ex);
            }

            resolvedSteps.Add((stepNumber, stepHandler, op));
        }

        Document document = context.Document.Document;
        string planGroupName = "BIMproxy: execute_batch plan #" + context.CallId;
        var planWarnings = new List<ToolWarning>();
        var planToolCall = new ToolCall<ExecuteBatchRequest>(
            context.Call.Application,
            context.Document,
            context.Request,
            planWarnings,
            context.Egress,
            context.ToolName,
            context.CallId,
            context.CancellationToken);
        var planHost = new WriteContext<ExecuteBatchRequest>(
            planToolCall,
            static _ => { },
            context.DialogWatch);
        var hostContext = new BatchHostContext(
            context.Call.Application,
            context.Document,
            planWarnings,
            context.Egress,
            context.CallId,
            planHost,
            IsDryRun: true,
            context.DialogWatch,
            context.CancellationToken,
            context.Call.Own);

        int totalCreate = 0;
        int totalModify = 0;
        int totalDelete = 0;
        int totalOwnModify = 0;
        int totalOwnDelete = 0;
        DeletedElementKinds combinedDeletedKinds = DeletedElementKinds.None;
        bool alwaysConfirm = false;
        string? offCharterTypeName = null;
        bool hasDestructiveStep = false;
        RiskLevel maxRisk = RiskLevel.Write;
        var priorResults = new List<JsonElement>(resolvedSteps.Count);

        // Isolated WriteTrackingScope (never committed) + TransactionGroup (always rolled back) so Plan leaves both
        // Document.IsModified and ModelVersionTracker untouched.
        using WriteTrackingScope tracking = _services.Versions.BeginWriteScope(context.Document.Id, planHost.ApplyDocumentChanges);
        using var planGroup = new TransactionGroup(document, planGroupName);
        if (planGroup.Start() != TransactionStatus.Started)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to start a transaction group for batch planning.",
                "Check that the document is editable and no command is active in Revit, then retry.");
        }

        planHost.BeginApply();
        try
        {
            for (int i = 0; i < resolvedSteps.Count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                (int stepNumber, IBatchWriteStep stepHandler, ExecuteBatchOperation op) = resolvedSteps[i];
                string toolName = stepHandler.Descriptor.Name;

                if (stepHandler.Descriptor.Risk == RiskLevel.Destructive)
                {
                    hasDestructiveStep = true;
                }

                try
                {
                    JsonElement resolvedArgs = BatchReferenceResolver.ResolveArguments(
                        stepNumber,
                        toolName,
                        op.Arguments,
                        priorResults);
                    IBatchPreparedStep prepared = stepHandler.Prepare(hostContext, resolvedArgs);
                    WritePlan stepPlan = prepared.Plan();

                    // The batch takes the highest risk of its steps: one step that overwrites a file is as risky as a delete.
                    RiskLevel stepRisk = prepared.EffectiveRisk(stepPlan);
                    if (stepRisk > maxRisk)
                    {
                        maxRisk = stepRisk;
                    }

                    if (stepRisk == RiskLevel.Destructive)
                    {
                        hasDestructiveStep = true;
                    }

                    totalCreate += stepPlan.CreateCount;
                    totalModify += stepPlan.ModifyCount;
                    totalDelete += stepPlan.DeleteCount;
                    totalOwnModify += stepPlan.OwnModifyCount;
                    totalOwnDelete += stepPlan.OwnDeleteCount;
                    combinedDeletedKinds |= stepPlan.DeletedKinds;
                    alwaysConfirm |= stepPlan.AlwaysConfirm;

                    // The charter confirmation of a step must survive in the batch plan.
                    offCharterTypeName ??= stepPlan.OffCharterTypeName;

                    // Apply steps 1..N-1 inside the rolled-back group so later steps can resolve $<step>.* ids and validate
                    // against elements created or modified by earlier steps.
                    if (i < resolvedSteps.Count - 1)
                    {
                        BatchStepOutcome outcome = prepared.Apply(stepPlan.Summary);
                        priorResults.Add(outcome.WriteResultJson);
                    }
                }
                catch (BimproxyException ex)
                {
                    throw BatchReferenceResolver.WrapStepException(stepNumber, toolName, ex);
                }
                catch (Exception ex) when (RevitRefusal.Is(ex))
                {
                    throw BatchReferenceResolver.WrapStepException(stepNumber, toolName, RevitRefusal.ToException(ex));
                }
#pragma warning disable CA1031 // A bug in a step is named by step and tool, then reported as internal_error.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    throw BatchReferenceResolver.WrapUnexpectedStepException(stepNumber, toolName, ex);
                }
            }
        }
        finally
        {
            planHost.EndApply();
            if (planGroup.GetStatus() == TransactionStatus.Started)
            {
                _ = planGroup.RollBack();
            }
        }

        string summary = BatchReferenceResolver.BuildBatchSummary(
            resolvedSteps.Count,
            totalCreate,
            totalModify,
            totalDelete);

        var totalPlan = new WritePlan(
            CreateCount: totalCreate,
            ModifyCount: totalModify,
            DeleteCount: totalDelete,
            DeletedKinds: combinedDeletedKinds,
            Summary: summary,
            AlwaysConfirm: alwaysConfirm,
            OffCharterTypeName: offCharterTypeName,
            OwnModifyCount: totalOwnModify,
            OwnDeleteCount: totalOwnDelete);

        return new BatchPlanOutcome(totalPlan, hasDestructiveStep, maxRisk);
    }

    /// <summary>Executes every step's <c>Apply</c> in order inside the outer batch's <c>TransactionGroup</c>.</summary>
    internal ExecuteBatchResult ApplyBatch(
        WriteContext<ExecuteBatchRequest> context,
        out IReadOnlyList<IBatchPreparedStep> appliedSteps)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        IReadOnlyList<ExecuteBatchOperation> operations = context.Request.Operations;
        var hostContext = new BatchHostContext(
            context.Call.Application,
            context.Document,
            context.Call.Warnings,
            context.Egress,
            context.CallId,
            context,
            context.IsDryRun,
            context.DialogWatch,
            context.CancellationToken,
            context.Call.Own);

        var priorResults = new List<JsonElement>(operations.Count);
        var stepResults = new List<ExecuteBatchStepResult>(operations.Count);
        var preparedList = new List<IBatchPreparedStep>(operations.Count);

        for (int i = 0; i < operations.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int stepNumber = i + 1;
            ExecuteBatchOperation op = operations[i];
            string toolName = op.Tool.Trim();
            IBatchWriteStep stepHandler = _steps[toolName];
            context.BatchStep = stepNumber;

            try
            {
                JsonElement resolvedArgs = BatchReferenceResolver.ResolveArguments(
                    stepNumber,
                    toolName,
                    op.Arguments,
                    priorResults);
                IBatchPreparedStep prepared = stepHandler.Prepare(hostContext, resolvedArgs);
                WritePlan stepPlan = prepared.Plan();
                BatchStepOutcome outcome = prepared.Apply(stepPlan.Summary);

                // References between steps read the complete step result (outcome.WriteResultJson)
                priorResults.Add(outcome.WriteResultJson);
                preparedList.Add(prepared);
                CutLists cut = WriteResultLimits.Cut(outcome.Snapshot.Created, outcome.Snapshot.Modified, outcome.Snapshot.Deleted, WriteResult.MaxListedPerStep);
                stepResults.Add(new ExecuteBatchStepResult(
                    Step: stepNumber,
                    Tool: toolName,
                    Summary: stepPlan.Summary,
                    Created: cut.Created,
                    Modified: cut.Modified,
                    Deleted: cut.Deleted,
                    ChangeCount: outcome.Snapshot.TotalChanges,
                    CreatedTotal: cut.CreatedTotal,
                    ModifiedTotal: cut.ModifiedTotal,
                    DeletedTotal: cut.DeletedTotal));
            }
            catch (BimproxyException ex)
            {
                throw BatchReferenceResolver.WrapStepException(stepNumber, toolName, ex);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw BatchReferenceResolver.WrapStepException(stepNumber, toolName, RevitRefusal.ToException(ex));
            }
#pragma warning disable CA1031 // A bug in a step is named by step and tool, then reported as internal_error.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                throw BatchReferenceResolver.WrapUnexpectedStepException(stepNumber, toolName, ex);
            }
            finally
            {
                context.BatchStep = null;
            }
        }

        appliedSteps = preparedList;
        return new ExecuteBatchResult(stepResults.Count, stepResults);
    }

    private ToolDescriptor? ResolveCatalogDescriptor(string toolName) =>
        _catalog.TryGetValue(toolName, out ToolDescriptor? descriptor) ? descriptor : null;
}
