// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;

namespace BIMproxy.Revit.Tools;

/// <summary>Execution context of one write tool call, shared across <c>Plan</c> and <c>Apply</c>.</summary>
public sealed partial class WriteContext<TRequest> : IWriteContextHost
    where TRequest : WriteRequest
{
    /// <summary>Default number of items processed per internal chunk inside one <c>TransactionGroup</c>.</summary>
    public const int DefaultChunkSize = WriteChunks.DefaultChunkSize;

    private readonly ToolCall<TRequest> _call;
    private readonly Action<Transaction> _configureTransaction;
    private readonly CallDialogWatch? _dialogWatch;
    private readonly IWriteContextHost? _host;
    private readonly bool? _dryRunOverride;
    private readonly List<UndoOperation> _undoOperations = new();
    private readonly HashSet<long> _checkedForOwnership = new();
    private Action<IReadOnlyList<long>, IReadOnlyList<long>, IReadOnlyList<long>>? _activeStepDocumentChangesSink;
    private FailurePolicy? _failurePolicy;
    private bool _inApply;
    private bool _inTransaction;

    internal WriteContext(
        ToolCall<TRequest> call,
        Action<Transaction> configureTransaction,
        CallDialogWatch? dialogWatch = null)
    {
        _call = call ?? throw new ArgumentNullException(nameof(call));
        _configureTransaction = configureTransaction ?? throw new ArgumentNullException(nameof(configureTransaction));
        _dialogWatch = dialogWatch;
        Request = call.Request;
        ChangeLog = new WriteChangeLog();
    }

    internal WriteContext(
        ToolCall<TRequest> call,
        IWriteContextHost host,
        Action<Transaction> configureTransaction,
        bool isDryRun,
        CallDialogWatch? dialogWatch = null)
    {
        _call = call ?? throw new ArgumentNullException(nameof(call));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _configureTransaction = configureTransaction ?? throw new ArgumentNullException(nameof(configureTransaction));
        _dryRunOverride = isDryRun;
        _dialogWatch = dialogWatch;
        Request = call.Request;
        ChangeLog = new WriteChangeLog();
    }

    /// <summary>Gets the resolved target document.</summary>
    public ResolvedDocument Document => _call.Document;

    /// <summary>Gets the validated (and alias-rehydrated) request.</summary>
    public TRequest Request { get; internal set; }

    /// <summary>Gets a value indicating whether this context is a step of <c>execute_batch</c>.</summary>
    public bool IsInBatch => _host is not null;

    /// <summary>Gets the correlation id of this call.</summary>
    public string CallId => _call.CallId;

    /// <summary>Gets the MCP tool name.</summary>
    public string ToolName => _call.ToolName;

    /// <summary>Gets a value indicating whether this call is a dry run (rolled back before returning).</summary>
    public bool IsDryRun => _dryRunOverride ?? Request.DryRun;

    /// <summary>Gets the active egress filter for this project.</summary>
    public EgressFilter Egress => _call.Egress;

    /// <summary>Gets the cancellation token.</summary>
    public CancellationToken CancellationToken => _call.CancellationToken;

    /// <summary>Gets the number of inner transactions successfully committed during <c>Apply</c>.</summary>
    public int CommittedTransactionCount { get; private set; }

    internal ToolCall<TRequest> Call => _call;

    /// <summary>
    /// Counts how many of the elements this MCP session created in this document (not counted in the confirmation
    /// thresholds). Zero when the session is unknown or created nothing: the elements then count in full.
    /// </summary>
    /// <param name="ids">Ids of the elements the call will modify or delete.</param>
    /// <returns>The number of own elements among them.</returns>
    public int CountOwn(IEnumerable<long> ids)
    {
        if (ids is null)
        {
            throw new ArgumentNullException(nameof(ids));
        }

        OwnElementView? own = _call.Own;
        if (own is null || !own.HasAny)
        {
            return 0;
        }

        Document document = _call.Document.Document;
        var found = new List<(long Id, string UniqueId)>();
        foreach (long id in ids)
        {
            if (document.GetElement(new ElementId(id)) is { } element)
            {
                found.Add((id, element.UniqueId));
            }
        }

        return own.Count(found);
    }

    internal CallDialogWatch? DialogWatch => _dialogWatch;

    /// <summary>Gets or sets a value indicating whether the user confirmed or approved this call.</summary>
    internal bool UserConfirmed { get; set; }

    internal WriteChangeLog ChangeLog { get; }

    /// <summary>Gets or sets the state a handler keeps for this one call.</summary>
    internal object? HandlerState { get; set; }

    /// <summary>Gets the failures and warnings Revit raised in the transactions of this call.</summary>
    internal List<LastWriteFailure> RaisedFailures { get; } = [];

    /// <summary>
    /// Gets what the call does with Revit warnings (<c>onWarning</c>, <c>acceptWarnings</c>); throws <c>invalid_arguments</c>
    /// for a value or a failure name that does not exist.
    /// </summary>
    internal FailurePolicy FailurePolicy =>
        _failurePolicy ??= FailurePolicy.Create(Request.OnWarning, Request.AcceptWarnings, RevitFailureNames.Current);

    /// <summary>Gets a value indicating whether a Revit transaction was started by this call.</summary>
    internal bool ReachedTransaction { get; private set; }

    /// <summary>Gets or sets the 1-based batch step being applied, or null outside a batch.</summary>
    internal int? BatchStep { get; set; }

    internal IReadOnlyList<UndoOperation> UndoOperations => _undoOperations;

    /// <summary>
    /// Refuses the call with <c>element_owned_by_other</c> when one of the elements is borrowed by another user (or has a newer
    /// change in central) in a workshared model.
    /// </summary>
    public void EnsureEditable(params Element[] elements)
    {
        if (elements is null)
        {
            throw new ArgumentNullException(nameof(elements));
        }

        Document doc = _call.Document.Document;
        if (!doc.IsWorkshared || WorksharingCheck.IsDisabled)
        {
            return;
        }

        var ids = new List<ElementId>(elements.Length);
        foreach (Element element in elements)
        {
            if (element is not null)
            {
                ids.Add(element.Id);
            }
        }

        EnsureEditable(ids);
    }

    /// <summary>Same check as the check on elements, from element ids.</summary>
    public void EnsureEditable(IEnumerable<ElementId> elementIds)
    {
        if (elementIds is null)
        {
            throw new ArgumentNullException(nameof(elementIds));
        }

        Document doc = _call.Document.Document;
        if (!doc.IsWorkshared || WorksharingCheck.IsDisabled)
        {
            return;
        }

        var statuses = new List<ElementEditStatus>();
        var fresh = new List<long>();
        foreach (ElementId id in elementIds)
        {
            long value = RevitElements.ToInt64(id);
            if (_checkedForOwnership.Add(value))
            {
                fresh.Add(value);
                statuses.Add(WorksharingCheck.Read(doc, id));
            }
        }

        OwnershipRefusal? refusal = ElementOwnership.Decide(statuses);
        if (refusal is not null)
        {
            // Forget the ids so a later call of the same context is refused again rather than waved through.
            foreach (long value in fresh)
            {
                _ = _checkedForOwnership.Remove(value);
            }

            throw ElementOwnership.CreateException(refusal);
        }
    }

    /// <summary>Adds a non-blocking warning to the response envelope.</summary>
    public void Warn(string code, string message) => _call.Warn(code, message);

    internal void WarnPrefiltered(string code, string filteredMessage) => _call.WarnPrefiltered(code, filteredMessage);

    /// <summary>Returns a Revit warning to the AI with its failure id, its name and every element id.</summary>
    internal void WarnRevit(RevitFailureRecord warning)
    {
        // The description comes from Revit and may embed an element or family name: filtered as free text.
        string filteredDescription = Egress.FilterFreeText(warning.Description);
        _call.WarnPrefiltered(new ToolWarning(
            FailureClassifier.RevitWarningCode,
            (BatchStep is { } step ? "step " + step.ToString(CultureInfo.InvariantCulture) + ": " : string.Empty)
                + FailureClassifier.FormatWarningMessage(filteredDescription, warning.ElementIds),
            warning.FailureId.ToString("D"),
            warning.FailureName,
            warning.ElementIds));
    }

    /// <summary>
    /// Reports determinate progress (<paramref name="done"/> of <paramref name="total"/>) to the BIMproxy window and, when
    /// the MCP client supplied a progress token, forwards an MCP <c>notifications/progress</c> update.
    /// </summary>
    public void Report(int done, int total)
    {
        if (total <= 0)
        {
            return;
        }

        int clamped = done < 0 ? 0 : (done > total ? total : done);
        _call.ReportProgress(clamped, total);
    }

    /// <summary>Records an element created by this call.</summary>
    public void RecordCreated(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        RecordCreated(RevitElements.ToRef(element));
    }

    /// <summary>Records an element created by this call.</summary>
    public void RecordCreated(ElementRef element)
    {
        ChangeLog.RecordCreated(element);
        _host?.RecordCreatedFromStep(element);
    }

    /// <summary>Records an element modified by this call.</summary>
    public void RecordModified(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        RecordModified(RevitElements.ToRef(element));
    }

    /// <summary>Records an element modified by this call.</summary>
    public void RecordModified(ElementRef element)
    {
        ChangeLog.RecordModified(element);
        _host?.RecordModifiedFromStep(element);
    }

    /// <summary>Records one before/after value change on an element.</summary>
    public void RecordChange(long elementId, string field, ParameterData? before, ParameterData? after)
    {
        ChangeLog.RecordChange(elementId, field, before, after);
        _host?.RecordChangeFromStep(elementId, field, before, after);
    }

    /// <summary>Records one before/after value change on an element.</summary>
    public void RecordChange(ElementId elementId, string field, ParameterData? before, ParameterData? after)
    {
        if (elementId is null)
        {
            throw new ArgumentNullException(nameof(elementId));
        }

        RecordChange(RevitElements.ToInt64(elementId), field, before, after);
    }

    /// <summary>
    /// Counts the transactions that a script committed on its own (<c>execute_csharp</c> in write mode, ADR 0027): they are not
    /// opened through <see cref="Transaction(string, Action)"/>, so the pipeline would otherwise see no commit and roll the
    /// whole group back.
    /// </summary>
    internal void NoteTransactionsCommittedByScript() => CommittedTransactionCount++;

    internal void BeginApply() => _inApply = true;

    internal void EndApply() => _inApply = false;

    internal void ApplyDocumentChanges(IReadOnlyList<long> addedIds, IReadOnlyList<long> modifiedIds, IReadOnlyList<long> deletedIds)
    {
        Document document = Document.Document;

        // Elements Revit touches on its own (no category, plain data class) are kept out of what is shown and counted.
        var internalIds = new HashSet<long>();
        var addedRefs = new List<ElementRef>(addedIds.Count);
        foreach (long id in addedIds)
        {
            if (document.GetElement(new ElementId(id)) is { } element)
            {
                addedRefs.Add(RevitElements.ToRef(element));
                if (IsInternalElement(element))
                {
                    _ = internalIds.Add(id);
                }
            }
        }

        var modifiedRefs = new List<ElementRef>(modifiedIds.Count);
        foreach (long id in modifiedIds)
        {
            if (document.GetElement(new ElementId(id)) is { } element)
            {
                modifiedRefs.Add(RevitElements.ToRef(element));
                if (IsInternalElement(element))
                {
                    _ = internalIds.Add(id);
                }
            }
        }

        ChangeLog.ApplyDocumentChanges(addedRefs, modifiedRefs, deletedIds, internalIds);
        _activeStepDocumentChangesSink?.Invoke(addedIds, modifiedIds, deletedIds);
    }

    private static bool IsInternalElement(Element element) =>
        InternalElementRules.IsInternal(element.Category is not null, element.GetType().Name);

    T IWriteContextHost.RunTransaction<T>(string name, Action<Transaction> stepConfigure, Func<T> body)
    {
        if (!_inApply)
        {
            throw new InvalidOperationException("WriteContext.Transaction may only be called during Apply, never during Plan.");
        }

        if (_inTransaction)
        {
            throw new InvalidOperationException("Nested transactions are not allowed inside WriteContext.Transaction.");
        }

        return ExecuteLocalTransaction(name, stepConfigure, body);
    }

    void IWriteContextHost.RecordCreatedFromStep(ElementRef element) => RecordCreated(element);

    void IWriteContextHost.RecordModifiedFromStep(ElementRef element) => RecordModified(element);

    void IWriteContextHost.RecordChangeFromStep(long elementId, string field, ParameterData? before, ParameterData? after) =>
        RecordChange(elementId, field, before, after);

    void IWriteContextHost.RecordUndoOperationFromStep(UndoOperation operation) => RecordUndoOperation(operation);

    void IWriteContextHost.SetActiveStepDocumentChangesSink(Action<IReadOnlyList<long>, IReadOnlyList<long>, IReadOnlyList<long>>? sink) =>
        _activeStepDocumentChangesSink = sink;
}
