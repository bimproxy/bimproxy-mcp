// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Expert;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Verification;

namespace BIMproxy.Revit.Tools;

/// <summary>Base class of every write, destructive and script tool (docs/adr/0020-write-pipeline.md §1).</summary>
public abstract class RevitWriteHandler<TRequest, TData> : RevitToolHandler<TRequest, WriteResult<TData>>, IBatchWriteStep
    where TRequest : WriteRequest
{
    /// <summary>Warning code attached when the caller omits <c>modelVersion</c>.</summary>
    public const string ModelVersionNotCheckedWarning = "model_version_not_checked";

    /// <summary>Initializes a new instance.</summary>
    protected RevitWriteHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <summary>
    /// Step 4 (ADR 0020 §1.4): validates arguments against the model without changing it and returns the expected impact.
    /// Opening transactions inside <c>Plan</c> is forbidden and refused at runtime.
    /// </summary>
    protected abstract WritePlan Plan(WriteContext<TRequest> context);

    /// <summary>
    /// Step 6 (ADR 0020 §1.6): applies the change through one or more
    /// <see cref="WriteContext{TRequest}.Transaction(string, Action)"/> calls inside the handler's assimilated
    /// <c>TransactionGroup</c>.
    /// </summary>
    protected abstract TData Apply(WriteContext<TRequest> context);

    /// <summary>
    /// Step 2 hook (ADR 0020 §1.2): rehydrates BIMproxy aliases in request properties marked with
    /// <see cref="Contracts.Privacy.ModelTextInputAttribute"/>.
    /// </summary>
    protected virtual TRequest RehydrateHook(WriteContext<TRequest> context) =>
        AliasRehydrator.Rehydrate(context.Request, RequestTypeInfo, context.Egress);

    /// <summary>
    /// Step 5 hook (ADR 0020 §1.5): evaluates thresholds and confirmation policy before writing. Never called on a dry run.
    /// </summary>
    protected virtual PolicyDecision PolicyHook(WriteContext<TRequest> context, WritePlan plan) =>
        EvaluatePolicy(context, plan, DeclaredRiskHook(context, plan));

    /// <summary>Gets the risk the policy evaluates for this call: the declared risk of the tool.</summary>
    protected virtual RiskLevel DeclaredRiskHook(WriteContext<TRequest> context, WritePlan plan) => Descriptor.Risk;

    /// <summary>
    /// Gets a value indicating whether the deletions and modifications of this call count in the cumulative thresholds of the
    /// document (ADR 0020 §3). False for <c>undo_action</c>, which only brings the model back to an earlier state.
    /// </summary>
    protected virtual bool UsesCumulativeThresholds => true;

    /// <summary>Gets the risk to evaluate for a call that may overwrite an existing file on disk.</summary>
    protected RiskLevel RiskForFileOverwrite(bool overwritesFile) =>
        overwritesFile && Services.Settings.Current.EffectiveApprovalMode.RequiresApproval(RiskLevel.Destructive)
            ? RiskLevel.Destructive
            : Descriptor.Risk;

    /// <summary>Evaluates thresholds and confirmation policy for the specified declared risk level.</summary>
    protected PolicyDecision EvaluatePolicy(WriteContext<TRequest> context, WritePlan plan, RiskLevel declaredRisk)
    {
        WriteImpact planImpact = ToImpact(plan);

        WriteThresholds thresholds = Services.Settings.Current.EffectiveThresholds;
        ApprovalModeSettings approvalMode = Services.Settings.Current.EffectiveApprovalMode;

        // Deletions and modifications that earlier calls made on this document within the window count too.
        WriteSafetyState? safety = Services.Safety;
        // The elements this session created count in neither the call nor the window.
        RecentWrites recent = default;

        // A call that only deletes the session's own work is free whatever the window holds: it is not weighed against it.
        if (safety is not null && UsesCumulativeThresholds && !planImpact.IsAllOwnDeletion)
        {
            recent = safety.Cumulative.GetRecentWrites(context.Document.Id, thresholds.CumulativeWindow);
        }

        int recentModify = recent.Modified;
        int recentDelete = recent.Deleted;
        WriteImpact impact = recentModify > 0 || recentDelete > 0
            ? planImpact with
            {
                ModifyCount = AddSaturated(plan.ModifyCount, recentModify),
                DeleteCount = AddSaturated(plan.DeleteCount, recentDelete),
                OwnModifyCount = AddSaturated(plan.OwnModifyCount, recent.OwnModified),
                OwnDeleteCount = AddSaturated(plan.OwnDeleteCount, recent.OwnDeleted),
            }
            : planImpact;

        bool approvedInRevit = Services.Approvals?.TryConsumeGrant(context.CallId, Descriptor.Name) == true;
        PolicyDecision decision = WritePolicy.Decide(
            declaredRisk,
            impact,
            thresholds,
            context.Request.Confirm,
            scriptEnabled: false,
            approvalMode: approvalMode,
            approvedInRevit: approvedInRevit,
            deletedByThisCall: planImpact.CountedDelete);

        // Earlier deletions in the window count for the thresholds, not for this call.
        decision = decision with { Reversible = plan.DeleteCount == 0 };

        if (decision.Action == PolicyAction.Refuse)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                decision.Reason ?? "This operation is refused by policy.",
                "Enable the required capability in BIMproxy settings before retrying.");
        }

        string cumulativeNote = recentModify > 0 || recentDelete > 0
            ? string.Format(
                CultureInfo.InvariantCulture,
                " (including {0} modified and {1} deleted by earlier calls in the last {2} minute(s))",
                recentModify,
                recentDelete,
                thresholds.CumulativeWindowMinutes)
            : string.Empty;

        // The plan the user is asked about is remembered, under the call.
        PlanFingerprint fingerprint = PlanFingerprint.From(planImpact);
        if (decision.Action == PolicyAction.Confirm)
        {
            if (safety is not null)
            {
                safety.Plans.Record(fingerprint, LedgerKeys(context));
            }

            throw ConfirmationRequired(
                plan,
                decision,
                (decision.Reason ?? "This operation requires user confirmation before applying.") + cumulativeNote,
                fingerprint,
                recentModify,
                recentDelete);
        }

        bool userConfirmed = decision.Reason is not null && (approvedInRevit || context.Request.Confirm);
        string[]? ledgerKeys = userConfirmed && safety is not null ? LedgerKeys(context) : null;
        if (ledgerKeys is not null
            && safety!.Plans.TryGet(ledgerKeys) is { } approved
            && fingerprint.Exceeds(approved))
        {
            safety.Plans.Record(fingerprint, ledgerKeys);
            throw ConfirmationRequired(
                plan,
                decision,
                "The change is larger than the one the user was asked to confirm (" + approved + " -> " + fingerprint + "); the user must confirm the new plan.",
                fingerprint,
                recentModify,
                recentDelete);
        }

        context.UserConfirmed = userConfirmed;
        // The label is journaled and, through it, reported to the AI as `authorization`.
        if (ApprovalDecisions.Of(decision, approvedInRevit, context.Request.Confirm) is { } approvalLabel)
        {
            context.Call.SetApprovalDecision(approvalLabel);
        }

        return decision;
    }

    private static WriteImpact ToImpact(WritePlan plan) =>
        new(
            plan.CreateCount,
            plan.ModifyCount,
            plan.DeleteCount,
            ToSensitiveKinds(plan.DeletedKinds),
            plan.Summary,
            plan.AlwaysConfirm,
            plan.OffCharterTypeName,
            plan.OwnModifyCount,
            plan.OwnDeleteCount);

    private static int AddSaturated(int a, int b) => (int)Math.Min(int.MaxValue, (long)a + b);

    private string[] LedgerKeys(WriteContext<TRequest> context)
    {
        JsonElement request = JsonSerializer.SerializeToElement(context.Request, RequestTypeInfo);
        return
        [
            PlanApprovalLedger.CallKey(context.CallId),
            PlanApprovalLedger.ArgumentsKey(context.Document.Id, Descriptor.Name, PlanApprovalLedger.HashRequest(request)),
        ];
    }

    private BimproxyException ConfirmationRequired(
        WritePlan plan,
        PolicyDecision decision,
        string reason,
        PlanFingerprint fingerprint,
        int cumulativeModify,
        int cumulativeDelete)
    {
        var detailPairs = new List<(string Key, string Value)>
        {
            ("summary", plan.Summary),
            ("createCount", plan.CreateCount.ToString(CultureInfo.InvariantCulture)),
            ("modifyCount", plan.ModifyCount.ToString(CultureInfo.InvariantCulture)),
            ("deleteCount", plan.DeleteCount.ToString(CultureInfo.InvariantCulture)),
            ("reversible", decision.Reversible ? "true" : "false"),
            ("effectiveRisk", FormatRisk(decision.EffectiveRisk)),
            ("reason", reason),
            ("tool", Descriptor.Name),
            ("planFingerprint", fingerprint.ToString()),
        };
        if (!decision.Reversible)
        {
            // This handler only writes in a transaction: what BIMproxy cannot restore, Revit's own Undo can.
            detailPairs.Add(("undoInRevit", "true"));
        }

        if (plan.OwnModifyCount > 0 || plan.OwnDeleteCount > 0)
        {
            detailPairs.Add(("ownModifyCount", plan.OwnModifyCount.ToString(CultureInfo.InvariantCulture)));
            detailPairs.Add(("ownDeleteCount", plan.OwnDeleteCount.ToString(CultureInfo.InvariantCulture)));
        }

        if (cumulativeModify > 0 || cumulativeDelete > 0)
        {
            detailPairs.Add(("cumulativeModifyCount", cumulativeModify.ToString(CultureInfo.InvariantCulture)));
            detailPairs.Add(("cumulativeDeleteCount", cumulativeDelete.ToString(CultureInfo.InvariantCulture)));
        }

        if (decision.RequiresRevitApproval)
        {
            detailPairs.Add(("approvalTarget", ApprovalProtocol.RevitApprovalTarget));
        }

        string hint = decision.RequiresRevitApproval
            ? "Waiting for the user to approve or refuse this change in the BIMproxy window in Revit."
            : "Ask the user to confirm this change in the conversation, then retry with confirm: true and the same idempotencyKey.";

        return new BimproxyException(
            ErrorCodes.ConfirmationRequired,
            reason,
            hint,
            ErrorDetails.Technical(detailPairs.ToArray()));
    }

    /// <summary>Transaction configuration hook (ADR 0020 §5): attaches the BIMproxy failures preprocessor.</summary>
    protected virtual void ConfigureTransactionHook(WriteContext<TRequest> context, Transaction transaction)
    {
    }

    /// <summary>Returns the Revit <c>TransactionGroup</c> name used for this call.</summary>
    protected virtual string GetTransactionGroupName(WriteContext<TRequest> context) =>
        "BIMproxy: " + Descriptor.Name + " #" + context.CallId;

    /// <summary>Called once after the transaction group was assimilated (never on dry runs, errors or rollbacks).</summary>
    protected virtual void OnCommitted(WriteContext<TRequest> context)
    {
    }

    /// <summary>Gets whether <see cref="Apply"/> runs inside the call's <c>TransactionGroup</c> (the default).</summary>
    protected virtual bool UsesTransactionGroup(WriteContext<TRequest> context) => true;

    /// <summary>
    /// Gets whether a rollback of the call's group that does not end in <c>RolledBack</c> fails the call with
    /// <c>revit_failure</c> instead of being ignored (a script in read mode: the guarantee that it changed nothing).
    /// </summary>
    protected virtual bool RequiresVerifiedRollback(WriteContext<TRequest> context) => false;

    /// <summary>
    /// Gets whether a call that should be committed (a script in write mode) fails with <c>revit_failure</c> when its group is
    /// no longer open at the end, instead of being returned as if all went well.
    /// </summary>
    protected virtual bool RequiresVerifiedCommit(WriteContext<TRequest> context) => false;

    /// <summary>Gets a value indicating whether this handler persists an <see cref="UndoRecord"/> on real commits.</summary>
    protected virtual bool ShouldSaveUndoRecord => true;

    /// <summary>Gets whether this call persists an <see cref="UndoRecord"/> on a real commit.</summary>
    protected virtual bool ShouldSaveUndoRecordFor(WriteContext<TRequest> context) => ShouldSaveUndoRecord;

    /// <summary>Tells why this step, applied inside <c>execute_batch</c>.</summary>
    private string? DescribeUndoBlock(WriteContext<TRequest> context, WriteChangeSnapshot changes)
    {
        UndoAvailability availability = BuildUndoHook(context, changes);
        if (!availability.Available)
        {
            string reason = availability.Reason ?? "not_undoable";
            return reason is UndoUnavailableReasons.NoChanges or UndoUnavailableReasons.DryRun ? null : reason;
        }

        return ShouldSaveUndoRecord ? null : "not_undoable";
    }

    /// <summary>Undo availability hook (ADR 0020 §7).</summary>
    protected virtual UndoAvailability BuildUndoHook(WriteContext<TRequest> context, WriteChangeSnapshot changes)
    {
        if (context.IsDryRun)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun);
        }

        // Tools that delete on purpose (delete_elements, delete_level, a batch with such a step) override this hook.
        if (Descriptor.Risk is RiskLevel.Destructive && changes.Deleted.Count > 0)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.ContainsDeletions);
        }

        if (changes.Created.Count == 0 && context.UndoOperations.Count == 0)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.NoChanges);
        }

        return UndoAvailability.ForCall(context.CallId);
    }

    /// <inheritdoc />
    protected sealed override WriteResult<TData> Execute(ToolCall<TRequest> toolCall)
    {
        if (toolCall.Document.Document.IsLinked)
        {
            throw new BimproxyException(
                ErrorCodes.DocumentReadOnly,
                "A linked Revit document cannot be modified.",
                "Target the host document instead (omit 'documentId' or pass the host document id).");
        }

        using var dialogWatch = new CallDialogWatch(toolCall.Application, Services.Dialogs?.BeginCall(toolCall.CallId, toolCall.ToolName, toolCall.Egress));
        WriteContext<TRequest>? context = null;
        context = new WriteContext<TRequest>(toolCall, tx => ConfigureTransactionHook(context!, tx), dialogWatch);

        // Everything after the context exists is reported to the last-write log.
        try
        {
            WriteResult<TData> result = ExecuteInContext(toolCall, context, dialogWatch);
            foreach (KnownDialogAnswer known in dialogWatch.KnownAnswers)
            {
                context.Warn(known.WarningCode, known.Note);
            }

            TryRecordLastWrite(context, toolCall.CallId, null);
            return result;
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            // A Revit refusal nobody anticipated: actionable revit_failure for the AI.
            BimproxyException refusal = RevitRefusal.ToException(ex);
            TryRecordLastWrite(context, toolCall.CallId, refusal);
            throw refusal;
        }
        catch (Exception ex)
        {
            TryRecordLastWrite(context, toolCall.CallId, ex);
            throw;
        }
    }

    private void TryRecordLastWrite(WriteContext<TRequest> context, string callId, Exception? error)
    {
#pragma warning disable CA1031 // The report is a diagnostic aid: it must never mask the result or the original error of the write.
        try
        {
            RecordLastWrite(context, callId, error);
        }
        catch (Exception ex)
#pragma warning restore CA1031
        {
            System.Diagnostics.Trace.TraceWarning("BIMproxy: the last-write report could not be recorded (" + ex.GetType().Name + ").");
        }
    }

    private void RecordLastWrite(WriteContext<TRequest> context, string callId, Exception? error)
    {
        if (context.IsDryRun || Services.Safety is null || context.Document is null)
        {
            return;
        }

        // A refusal before any transaction (confirmation, model version, validation) keeps the report of the previous write.
        if (error is not null && !context.ReachedTransaction && context.RaisedFailures.Count == 0)
        {
            return;
        }

        string outcome = error is null
            ? LastWriteLog.Applied
            : error is OperationCanceledException ? LastWriteLog.Cancelled : LastWriteLog.Failed;
        Services.Safety.LastWrite.Record(new LastWriteReport(
            Descriptor.Name,
            callId,
            context.Document.Id,
            DateTimeOffset.UtcNow,
            outcome,
            error is null ? null : (error as BimproxyException)?.Code ?? ErrorCodes.InternalError,
            [.. context.RaisedFailures]));
    }

    private WriteResult<TData> ExecuteInContext(ToolCall<TRequest> toolCall, WriteContext<TRequest> context, CallDialogWatch dialogWatch)
    {
        // Step 2: Rehydrate aliases.
        context.Request = RehydrateHook(context);
        context.Request = PointReferenceResolver.Resolve(context.Request, RequestTypeInfo, context.Document.Document, context.Egress, context);

        // onWarning and acceptWarnings are checked before anything runs, dry runs included.
        _ = context.FailurePolicy;

        // Step 3: Check modelVersion concurrency token.
        CheckModelVersion(context);
        context.CancellationToken.ThrowIfCancellationRequested();

        // Step 4: Plan (read-only validation + counted impact).
        WritePlan plan = WithOwnNote(Plan(context));
        context.CancellationToken.ThrowIfCancellationRequested();

        // Step 5: Policy check (skipped for dry runs per ADR 0020 §1.7 & §3).
        string? effectiveRisk = null;
        if (!context.IsDryRun)
        {
            PolicyDecision decision = PolicyHook(context, plan);
            if (decision.EffectiveRisk != Descriptor.Risk)
            {
                effectiveRisk = FormatRisk(decision.EffectiveRisk);
            }

            context.CancellationToken.ThrowIfCancellationRequested();
        }

        // Steps 6, 7, 8: Execute inside one TransactionGroup; assimilate on commit.
        string groupName = GetTransactionGroupName(context);
        if (!UsesTransactionGroup(context))
        {
            return ExecuteWithoutGroup(context, plan, groupName, effectiveRisk, dialogWatch);
        }

        TData data;
        WriteChangeSnapshot snapshot;
        WriteCheck? check;
        bool committed = false;

        using (WriteTrackingScope tracking = Services.Versions.BeginWriteScope(context.Document.Id, context.ApplyDocumentChanges))
        using (var group = new TransactionGroup(context.Document.Document, groupName))
        {
            if (group.Start() != TransactionStatus.Started)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused to start a transaction group.",
                    "Check that the document is editable and no command is active in Revit, then retry.");
            }

            context.BeginApply();
            try
            {
                data = Apply(context);
                dialogWatch.ThrowIfDialogShown();
                context.CancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                if (group.GetStatus() == TransactionStatus.Started)
                {
                    _ = group.RollBack();
                }

                throw;
            }
            finally
            {
                context.EndApply();
            }

            snapshot = context.ChangeLog.Snapshot();

            // The check reads the state this call produces, before the group is rolled back (dry run) or kept.
            check = ComputeCheck(context, snapshot);

            if (context.IsDryRun || context.CommittedTransactionCount == 0)
            {
                if (group.GetStatus() == TransactionStatus.Started)
                {
                    TransactionStatus rolledBack = group.RollBack();
                    if (rolledBack != TransactionStatus.RolledBack && RequiresVerifiedRollback(context))
                    {
                        throw new BimproxyException(
                            ErrorCodes.RevitFailure,
                            "Revit did not roll back this call (status " + rolledBack + "): the model may hold changes of a script that must not change it.",
                            "Ask the user to check the model, and undo with Ctrl+Z in Revit if something changed.");
                    }
                }
            }
            else if (group.GetStatus() == TransactionStatus.Started)
            {
                if (group.Assimilate() != TransactionStatus.Committed)
                {
                    throw new BimproxyException(
                        ErrorCodes.RevitFailure,
                        "Revit refused to assimilate the transaction group.",
                        "Check Revit for warnings or worksharing ownership issues, then retry.");
                }

                tracking.Commit(groupName);
                committed = true;
            }
            else if (RequiresVerifiedCommit(context))
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "The transaction group of this call is no longer open (status " + group.GetStatus() + "), so BIMproxy cannot confirm what was committed.",
                    "Ask the user to check the model, and undo with Ctrl+Z in Revit if something changed.");
            }
        }

        // Step 9: Persist UndoRecord (when committed), record live-view highlight, and build WriteResult<TData>. The change is
        // committed: nothing below may turn it into an error.
        UndoAvailability undo = BuildUndoSafely(context, snapshot);
        if (committed)
        {
            RunOnCommitted(context);
            if (ShouldSaveUndoRecordFor(context))
            {
                // Side-effect deletions of tools that do not delete on purpose never block undo (see BuildUndoHook).
                bool keepDeletions = string.Equals(undo.Reason, UndoUnavailableReasons.ContainsDeletions, StringComparison.Ordinal);
                if (!TrySaveUndoRecord(context, snapshot, keepDeletions))
                {
                    undo = UndoAvailability.Unavailable(UndoRecordNotSavedReason);
                }
            }

            Services.Pending?.OnWriteCommitted(context.Document, context.CallId, Descriptor.Name, snapshot);
            RecordCumulative(context, plan, snapshot);
            UpdateOwnElements(context, snapshot);
            IReadOnlyList<ElementRef> highlighted = LiveViewSelector.SelectForWrite(
                snapshot.Created,
                snapshot.Modified,
                isDryRun: false);
            toolCall.RecordLiveViewHighlight(highlighted);
        }

        // Only the response is cut (ADR 0031 section 7): undo, live view.
        CutLists cut = WriteResultLimits.Cut(snapshot.Created, snapshot.Modified, snapshot.Deleted);
        return new WriteResult<TData>(
            data,
            context.IsDryRun,
            plan.Summary,
            cut.Created,
            cut.Modified,
            cut.Deleted,
            WriteResultLimits.CutChanges(snapshot.Changes),
            snapshot.TotalChanges,
            undo,
            EffectiveRisk: effectiveRisk,
            Check: check,
            CreatedTotal: cut.CreatedTotal,
            ModifiedTotal: cut.ModifiedTotal,
            DeletedTotal: cut.DeletedTotal,
            Resolved: PointReferenceResolver.ResolvedOf(context));
    }

    private WriteResult<TData> ExecuteWithoutGroup(
        WriteContext<TRequest> context,
        WritePlan plan,
        string groupName,
        string? effectiveRisk,
        CallDialogWatch dialogWatch)
    {
        TData data;
        WriteChangeSnapshot snapshot;
        WriteCheck? check;
        using (WriteTrackingScope tracking = Services.Versions.BeginWriteScope(context.Document.Id, context.ApplyDocumentChanges))
        {
            context.BeginApply();
            try
            {
                data = Apply(context);
                if (context.IsDryRun)
                {
                    dialogWatch.ThrowIfDialogShown();
                    context.CancellationToken.ThrowIfCancellationRequested();
                }
                else
                {
                    // Nothing can be rolled back here: the model already changed. Say so instead of claiming a rollback.
                    if (dialogWatch.DialogShown)
                    {
                        context.Warn(
                            "applied_not_rolled_back",
                            "Revit displayed a dialog while the change was applied. The change WAS applied and was NOT rolled back (this operation cannot be); the dialog was left for the user.");
                    }
                    else if (context.CancellationToken.IsCancellationRequested)
                    {
                        context.Warn(
                            "applied_not_rolled_back",
                            "The call was cancelled after the change was applied. The change WAS applied and was NOT rolled back (this operation cannot be).");
                    }
                }
            }
            finally
            {
                context.EndApply();
            }

            snapshot = context.ChangeLog.Snapshot();
            check = ComputeCheck(context, snapshot);
            if (!context.IsDryRun)
            {
                tracking.Commit(groupName);
            }
        }

        UndoAvailability undo = BuildUndoSafely(context, snapshot);
        if (!context.IsDryRun)
        {
            RunOnCommitted(context);
            RecordCumulative(context, plan, snapshot);
            UpdateOwnElements(context, snapshot);
        }

        // Only the response is cut (ADR 0031 section 7): undo, live view.
        CutLists cut = WriteResultLimits.Cut(snapshot.Created, snapshot.Modified, snapshot.Deleted);
        return new WriteResult<TData>(
            data,
            context.IsDryRun,
            plan.Summary,
            cut.Created,
            cut.Modified,
            cut.Deleted,
            WriteResultLimits.CutChanges(snapshot.Changes),
            snapshot.TotalChanges,
            undo,
            EffectiveRisk: effectiveRisk,
            Check: check,
            CreatedTotal: cut.CreatedTotal,
            ModifiedTotal: cut.ModifiedTotal,
            DeletedTotal: cut.DeletedTotal,
            Resolved: PointReferenceResolver.ResolvedOf(context));
    }

    /// <summary>Computes the check of this call (ADR 0031), the one place where it is done.</summary>
    private WriteCheck? ComputeCheck(WriteContext<TRequest> context, WriteChangeSnapshot snapshot)
    {
        WriteCheckService? checks = Services.Checks;
        if (checks is null || !WriteCheckGuard.Applies(context.IsInBatch, context.CommittedTransactionCount, context.RaisedFailures.Count))
        {
            return null;
        }

        return WriteCheckGuard.Run(() => checks.Compute(context.Document.Document, snapshot, context.RaisedFailures));
    }

    /// <summary>Reason reported when the undo record of a committed call could not be stored.</summary>
    private const string UndoRecordNotSavedReason = "undo_record_not_saved";

    private UndoAvailability BuildUndoSafely(WriteContext<TRequest> context, WriteChangeSnapshot snapshot)
    {
        if (context.IsDryRun)
        {
            return BuildUndoHook(context, snapshot);
        }

#pragma warning disable CA1031 // The change is already committed: a failure here is reported as a warning, never as an error.
        try
        {
            return BuildUndoHook(context, snapshot);
        }
        catch (Exception ex)
#pragma warning restore CA1031
        {
            context.Warn(UndoRecordNotSavedReason, "The change was applied, but its undo availability could not be determined (" + ex.GetType().Name + ").");
            return UndoAvailability.Unavailable(UndoRecordNotSavedReason);
        }
    }

    private void RunOnCommitted(WriteContext<TRequest> context)
    {
#pragma warning disable CA1031 // The change is already committed: a failure of the post-commit step is reported as a warning, never as an error.
        try
        {
            OnCommitted(context);
        }
        catch (Exception ex)
#pragma warning restore CA1031
        {
            context.Warn(
                "post_commit_step_failed",
                "The change was applied, but a step that follows it failed (" + ex.GetType().Name + "). Check the model before retrying.");
        }
    }

    private bool TrySaveUndoRecord(WriteContext<TRequest> context, WriteChangeSnapshot snapshot, bool keepDeletions)
    {
#pragma warning disable CA1031 // The change is already committed: a failure to store the undo record is reported as a warning, never as an error.
        try
        {
            SaveUndoRecord(context, snapshot, keepDeletions);
            return true;
        }
        catch (Exception ex)
#pragma warning restore CA1031
        {
            context.Warn(
                UndoRecordNotSavedReason,
                "The change was applied, but its undo record could not be saved (" + ex.GetType().Name + "): automatic undo is unavailable, use Ctrl+Z in Revit.");
            return false;
        }
    }

    private void RecordCumulative(WriteContext<TRequest> context, WritePlan plan, WriteChangeSnapshot snapshot)
    {
        // What the user was asked about and confirmed is not counted again.
        if (Services.Safety is null || !UsesCumulativeThresholds || context.UserConfirmed)
        {
            return;
        }

        // Own elements that Revit modified along the way (panels, mullions of an own wall) are not counted either.
        int ownModified = context.Call.Own?.Count(snapshot.Modified.Select(static e => (e.Id, e.UniqueId))) ?? 0;
        Services.Safety.Cumulative.Record(
            context.Document.Id,
            Math.Max(plan.ModifyCount, snapshot.Modified.Count),
            Math.Max(plan.DeleteCount, snapshot.Deleted.Count),
            Math.Max(plan.OwnModifyCount, ownModified),
            plan.OwnDeleteCount);
    }

    private static WritePlan WithOwnNote(WritePlan plan) =>
        ToImpact(plan).IsAllOwnDeletion
            ? plan with
            {
                Summary = plan.Summary + string.Format(
                    CultureInfo.InvariantCulture,
                    " All {0} deleted element(s) were created by this session: no confirmation needed.",
                    plan.DeleteCount),
            }
            : plan.OwnModifyCount > 0 || plan.OwnDeleteCount > 0
            ? plan with
            {
                Summary = plan.Summary + string.Format(
                    CultureInfo.InvariantCulture,
                    " Created by this session, not counted toward the confirmation thresholds: {0} modified, {1} deleted.",
                    plan.OwnModifyCount,
                    plan.OwnDeleteCount),
            }
            : plan;

    /// <summary>
    /// Keeps the set of own elements in step with a committed write: what it created is the session's, what it deleted
    /// (an undo included) is no longer.
    /// </summary>
    private void UpdateOwnElements(WriteContext<TRequest> context, WriteChangeSnapshot snapshot)
    {
        if (Services.Safety is not { } safety)
        {
            return;
        }

        if (snapshot.Deleted.Count > 0)
        {
            safety.Own.Forget(context.Document.Id, snapshot.Deleted.Select(static deleted => deleted.Id));
        }

        // What Revit created behind the scenes (the views, dimensions and constraints that go with a level, the panels of a
        // wall...) is the session's too, exactly as the undo record keeps it: deleting the work removes them with it.
        IEnumerable<ElementRef> internalCreated = snapshot.InternalCreated ?? [];
        context.Call.Own?.Add(snapshot.Created.Concat(internalCreated).Select(static created => (created.Id, created.UniqueId)));
    }

    private void SaveUndoRecord(WriteContext<TRequest> context, WriteChangeSnapshot snapshot, bool keepDeletions)
    {
        if (snapshot.Created.Count == 0 && (snapshot.InternalCreated?.Count ?? 0) == 0 && context.UndoOperations.Count == 0 && (!keepDeletions || snapshot.Deleted.Count == 0))
        {
            return;
        }

        // The internal elements Revit created stay in the record (the filter only hides what is shown and counted).
        IReadOnlyList<ElementRef> internalCreated = snapshot.InternalCreated ?? [];
        var created = new UndoCreatedElement[snapshot.Created.Count + internalCreated.Count];
        for (int i = 0; i < snapshot.Created.Count; i++)
        {
            created[i] = new UndoCreatedElement(snapshot.Created[i].Id, snapshot.Created[i].UniqueId);
        }

        for (int i = 0; i < internalCreated.Count; i++)
        {
            created[snapshot.Created.Count + i] = new UndoCreatedElement(internalCreated[i].Id, internalCreated[i].UniqueId);
        }

        var deleted = new long[keepDeletions ? snapshot.Deleted.Count : 0];
        for (int i = 0; i < deleted.Length; i++)
        {
            deleted[i] = snapshot.Deleted[i].Id;
        }

        var record = new UndoRecord
        {
            CallId = context.CallId,
            Tool = Descriptor.Name,
            DocumentId = context.Document.Id,
            PostModelVersion = Services.Versions.GetToken(context.Document).ToString(),
            OpenGeneration = Services.Versions.GetOpenGeneration(context.Document),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            CreatedElements = created,
            Operations = [.. context.UndoOperations],
            DeletedElementIds = deleted,
        };

        Services.UndoStore.Save(record);
    }

    private static SensitiveDeletedKinds ToSensitiveKinds(DeletedElementKinds kinds)
    {
        SensitiveDeletedKinds result = SensitiveDeletedKinds.None;
        if ((kinds & DeletedElementKinds.View) != 0)
        {
            result |= SensitiveDeletedKinds.View;
        }

        if ((kinds & DeletedElementKinds.Sheet) != 0)
        {
            result |= SensitiveDeletedKinds.Sheet;
        }

        if ((kinds & DeletedElementKinds.Level) != 0)
        {
            result |= SensitiveDeletedKinds.Level;
        }

        if ((kinds & DeletedElementKinds.Family) != 0)
        {
            result |= SensitiveDeletedKinds.Family;
        }

        return result;
    }

    private static string FormatRisk(RiskLevel risk) => risk switch
    {
        RiskLevel.Read => "read",
        RiskLevel.View => "view",
        RiskLevel.Write => "write",
        RiskLevel.Destructive => "destructive",
        RiskLevel.Script => "script",
        _ => risk.ToString().ToLowerInvariant(),
    };

    private void CheckModelVersion(WriteContext<TRequest> context)
    {
        string? suppliedRaw = context.Request.ModelVersion;
        if (string.IsNullOrWhiteSpace(suppliedRaw))
        {
            context.Warn(
                ModelVersionNotCheckedWarning,
                "modelVersion was omitted; concurrent changes since your last read were not checked.");
            return;
        }

        if (!ModelVersionToken.TryParse(suppliedRaw, out ModelVersionToken supplied))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The 'modelVersion' token is malformed.",
                "Pass the exact 'modelVersion' returned by your last read, or omit it.");
        }

        ModelVersionToken current = Services.Versions.GetToken(context.Document);
        if (supplied.IsStaleComparedTo(current))
        {
            throw new BimproxyException(
                ErrorCodes.StaleModelVersion,
                "The model changed since the supplied modelVersion.",
                "Read the model again (or call get_changes_since) to inspect the latest state, then retry with the new modelVersion.",
                ErrorDetails.Technical(
                    ("suppliedModelVersion", suppliedRaw!),
                    ("currentModelVersion", current.ToString())));
        }
    }

    IBatchPreparedStep IBatchWriteStep.Prepare(
        BatchHostContext hostContext,
        JsonElement resolvedArguments)
    {
        TRequest parsed = Parse(resolvedArguments);
        var stepCall = new ToolCall<TRequest>(
            hostContext.Application,
            hostContext.Document,
            parsed,
            hostContext.Warnings,
            hostContext.Egress,
            Descriptor.Name,
            hostContext.CallId,
            hostContext.CancellationToken)
        {
            Own = hostContext.Own,
        };

        WriteContext<TRequest>? stepContext = null;
        stepContext = new WriteContext<TRequest>(
            stepCall,
            hostContext.Host,
            tx => ConfigureTransactionHook(stepContext!, tx),
            hostContext.IsDryRun,
            hostContext.DialogWatch);

        stepContext.Request = RehydrateHook(stepContext);
        stepContext.Request = PointReferenceResolver.Resolve(stepContext.Request, RequestTypeInfo, stepContext.Document.Document, stepContext.Egress, stepContext);
        return new PreparedBatchStep(this, stepContext, hostContext);
    }

    private sealed class PreparedBatchStep : IBatchPreparedStep
    {
        private readonly RevitWriteHandler<TRequest, TData> _handler;
        private readonly WriteContext<TRequest> _context;
        private readonly BatchHostContext _hostContext;

        public PreparedBatchStep(
            RevitWriteHandler<TRequest, TData> handler,
            WriteContext<TRequest> context,
            BatchHostContext hostContext)
        {
            _handler = handler;
            _context = context;
            _hostContext = hostContext;
        }

        public ToolDescriptor Descriptor => _handler.Descriptor;

        public string? UndoBlockedReason { get; private set; }

        public WritePlan Plan() => _handler.Plan(_context);

        public RiskLevel EffectiveRisk(WritePlan plan) => _handler.DeclaredRiskHook(_context, plan);

        public BatchStepOutcome Apply(string planSummary)
        {
            _hostContext.Host.SetActiveStepDocumentChangesSink(_context.ApplyDocumentChanges);
            _context.BeginApply();
            TData stepData;
            try
            {
                stepData = _handler.Apply(_context);
                _hostContext.DialogWatch?.ThrowIfDialogShown();
                _context.CancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                _context.EndApply();
                _hostContext.Host.SetActiveStepDocumentChangesSink(null);
            }

            WriteChangeSnapshot snapshot = _context.ChangeLog.Snapshot();
            if (!_context.IsDryRun)
            {
                UndoBlockedReason = _handler.DescribeUndoBlock(_context, snapshot);
            }

            var stepWriteResult = new WriteResult<TData>(
                stepData,
                _context.IsDryRun,
                planSummary,
                snapshot.Created,
                snapshot.Modified,
                snapshot.Deleted,
                snapshot.Changes,
                snapshot.TotalChanges,
                UndoAvailability.Unavailable("managed_by_batch"));

            // Filter the step's WriteResult through EgressFilter so later $<step>.<path> references only ever see anonymized
            // model text (never bypassing ADR 0016).
            var stepEnvelope = new ToolResponse<WriteResult<TData>>(
                stepWriteResult,
                _context.Document.Reference,
                _handler.Services.Versions.GetToken(_context.Document).ToString(),
                _handler.Units,
                _handler.Descriptor.UntrustedFields,
                Array.Empty<ToolWarning>());

            ToolCallResult filtered = _context.Egress.Success(stepEnvelope, _handler.ResponseTypeInfo);
            JsonElement writeResultJson;
            using (JsonDocument doc = JsonDocument.Parse(filtered.Content[0].Text ?? "{}"))
            {
                writeResultJson = doc.RootElement.GetProperty("data").Clone();
            }

            return new BatchStepOutcome(writeResultJson, snapshot);
        }

        public void OnCommitted() => _handler.OnCommitted(_context);
    }
}
