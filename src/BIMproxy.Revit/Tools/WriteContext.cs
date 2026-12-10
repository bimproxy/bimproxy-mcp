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
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;

namespace BIMproxy.Revit.Tools;

/// <summary>
/// Internal host contract allowing a batch step's <see cref="WriteContext{TRequest}"/> to delegate Revit sub-transactions,
/// change tracking, and undo recording into the enclosing batch context.
/// </summary>
internal interface IWriteContextHost
{
    T RunTransaction<T>(string name, Action<Transaction> stepConfigure, Func<T> body);

    void RecordCreatedFromStep(ElementRef element);

    void RecordModifiedFromStep(ElementRef element);

    void RecordChangeFromStep(long elementId, string field, ParameterData? before, ParameterData? after);

    void RecordUndoOperationFromStep(UndoOperation operation);

    void SetActiveStepDocumentChangesSink(Action<IReadOnlyList<long>, IReadOnlyList<long>, IReadOnlyList<long>>? sink);
}

/// <summary>Execution context of one write tool call, shared across <c>Plan</c> and <c>Apply</c>.</summary>
public sealed class WriteContext<TRequest> : IWriteContextHost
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

    internal CallDialogWatch? DialogWatch => _dialogWatch;

    /// <summary>Gets or sets a value indicating whether the user confirmed or approved this call.</summary>
    internal bool UserConfirmed { get; set; }

    internal WriteChangeLog ChangeLog { get; }

    /// <summary>Gets or sets the state a handler keeps for this one call.</summary>
    internal object? HandlerState { get; set; }

    /// <summary>Gets the failures and warnings Revit raised in the transactions of this call.</summary>
    internal List<LastWriteFailure> RaisedFailures { get; } = [];

    /// <summary>Gets a value indicating whether a Revit transaction was started by this call.</summary>
    internal bool ReachedTransaction { get; private set; }

    /// <summary>Gets or sets the 1-based batch step being applied, or null outside a batch.</summary>
    internal int? BatchStep { get; set; }

    internal IReadOnlyList<UndoOperation> UndoOperations => _undoOperations;

    /// <summary>Records one inverse undo operation before a value is modified.</summary>
    public void RecordUndoOperation(UndoOperation operation)
    {
        if (operation is null)
        {
            throw new ArgumentNullException(nameof(operation));
        }

        _undoOperations.Add(operation);
        _host?.RecordUndoOperationFromStep(operation);
    }

    /// <summary>Captures the current value of <paramref name="parameter"/> as an undo operation without recording it.</summary>
    public UndoOperation? CaptureUndoParameter(Element element, Parameter parameter, string parameterKey, bool isTypeParameter)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);
        return CaptureParameter(element, parameter, parameterKey, isTypeParameter);
    }

    /// <summary>Captures the current value of <paramref name="parameter"/> so <c>undo_action</c> can restore it later.</summary>
    public void RecordUndoParameter(Element element, Parameter parameter, string parameterKey, bool isTypeParameter)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (parameter is null)
        {
            throw new ArgumentNullException(nameof(parameter));
        }

        EnsureEditable(element);

        UndoOperation? op = CaptureParameter(element, parameter, parameterKey, isTypeParameter);
        if (op is not null)
        {
            RecordUndoOperation(op);
        }
    }

    private static UndoOperation? CaptureParameter(Element element, Parameter parameter, string parameterKey, bool isTypeParameter)
    {
        long id = RevitElements.ToInt64(element.Id);
        string uniqueId = element.UniqueId;

        // The undo clears it again where Revit allows it (see UndoApplier).
        if (!parameter.HasValue && parameter.StorageType != StorageType.None)
        {
            return new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.Unset);
        }

        return parameter.StorageType switch
        {
            StorageType.String => new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.Text,
                StringValue: parameter.AsString() ?? string.Empty),
            StorageType.Integer => new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.WholeNumber,
                IntValue: parameter.AsInteger()),
            StorageType.Double => new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.RealNumber,
                DoubleValue: parameter.AsDouble()),
            StorageType.ElementId => new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.ElementId,
                ElementIdValue: parameter.AsElementId() is { } eid ? RevitElements.ToInt64(eid) : -1L),
            _ => null,
        };
    }

    /// <summary>Captures the current <c>Element.Name</c> before renaming.</summary>
    public void RecordUndoElementName(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(element.Id),
            element.UniqueId,
            UndoOperationKind.SetElementName,
            ValueKind: UndoValueKind.Text,
            StringValue: element.Name));
    }

    /// <summary>Captures the current <c>Level.Elevation</c> (internal feet) before moving a level.</summary>
    public void RecordUndoLevelElevation(Level level)
    {
        if (level is null)
        {
            throw new ArgumentNullException(nameof(level));
        }

        EnsureEditable(level);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(level.Id),
            level.UniqueId,
            UndoOperationKind.SetLevelElevation,
            ValueKind: UndoValueKind.RealNumber,
            DoubleValue: level.Elevation));
    }

    /// <summary>
    /// Captures the current <c>LocationCurve</c> line endpoints (internal feet) before moving a curve-based element.
    /// </summary>
    public void RecordUndoLocationLine(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);

        if (element.Location is LocationCurve { Curve: Line line })
        {
            XYZ a = line.GetEndPoint(0);
            XYZ b = line.GetEndPoint(1);
            RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(element.Id),
                element.UniqueId,
                UndoOperationKind.SetLocationLine,
                PointA: [a.X, a.Y, a.Z],
                PointB: [b.X, b.Y, b.Z]));
        }
    }

    /// <summary>Captures the current <c>LocationPoint</c> position (internal feet) before moving a point-based element.</summary>
    public void RecordUndoLocationPoint(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);

        if (element.Location is LocationPoint lp)
        {
            XYZ p = lp.Point;
            RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(element.Id),
                element.UniqueId,
                UndoOperationKind.SetLocationPoint,
                PointA: [p.X, p.Y, p.Z]));
        }
    }

    /// <summary>Captures the current element type id before calling <c>Element.ChangeTypeId</c>.</summary>
    public void RecordUndoTypeId(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(element.Id),
            element.UniqueId,
            UndoOperationKind.SetTypeId,
            ValueKind: UndoValueKind.ElementId,
            ElementIdValue: RevitElements.ToInt64(element.GetTypeId())));
    }

    /// <summary>Records a wall flip inverse operation before calling <c>Wall.Flip()</c>.</summary>
    public void RecordUndoFlipWall(Wall wall)
    {
        if (wall is null)
        {
            throw new ArgumentNullException(nameof(wall));
        }

        EnsureEditable(wall);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(wall.Id),
            wall.UniqueId,
            UndoOperationKind.FlipWall));
    }

    /// <summary>Captures the current <c>View.ViewTemplateId</c> before applying or removing a template.</summary>
    public void RecordUndoViewTemplate(View view)
    {
        if (view is null)
        {
            throw new ArgumentNullException(nameof(view));
        }

        EnsureEditable(view);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(view.Id),
            view.UniqueId,
            UndoOperationKind.SetViewTemplateId,
            ValueKind: UndoValueKind.ElementId,
            ElementIdValue: RevitElements.ToInt64(view.ViewTemplateId)));
    }

    /// <summary>Captures the current <c>View.Scale</c> before changing view scale.</summary>
    public void RecordUndoViewScale(View view)
    {
        if (view is null)
        {
            throw new ArgumentNullException(nameof(view));
        }

        EnsureEditable(view);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(view.Id),
            view.UniqueId,
            UndoOperationKind.SetViewScale,
            ValueKind: UndoValueKind.WholeNumber,
            IntValue: view.Scale));
    }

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

    /// <summary>
    /// Processes <paramref name="items"/> in internal chunks (default 100) inside the call's <c>TransactionGroup</c>, opening
    /// one sub-transaction per chunk, reporting progress between chunks, and observing cancellation before and after each
    /// chunk.
    /// </summary>
    public void RunInChunks<TItem>(
        IReadOnlyList<TItem> items,
        string transactionName,
        Action<IReadOnlyList<TItem>> processChunk,
        int chunkSize = DefaultChunkSize)
    {
        if (items is null)
        {
            throw new ArgumentNullException(nameof(items));
        }

        if (string.IsNullOrWhiteSpace(transactionName))
        {
            throw new ArgumentException("Transaction name must not be empty.", nameof(transactionName));
        }

        if (processChunk is null)
        {
            throw new ArgumentNullException(nameof(processChunk));
        }

        WriteChunks.Execute(
            items,
            (chunk, chunkIndex, chunkCount) =>
            {
                string txName = chunkCount == 1
                    ? transactionName
                    : string.Format(CultureInfo.InvariantCulture, "{0} ({1}/{2})", transactionName, chunkIndex + 1, chunkCount);
                Transaction(txName, () => processChunk(chunk));
            },
            Report,
            CancellationToken,
            chunkSize);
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
    /// Opens one sub-transaction inside the call's <c>TransactionGroup</c>, executes <paramref name="body"/>, and commits it.
    /// Refuses execution outside <c>Apply</c> or nested inside another transaction.
    /// </summary>
    public void Transaction(string name, Action body)
    {
        if (body is null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        _ = Transaction(name, () =>
        {
            body();
            return 0;
        });
    }

    /// <summary>
    /// Opens one sub-transaction inside the call's <c>TransactionGroup</c>, executes <paramref name="body"/>, and commits it.
    /// Refuses execution outside <c>Apply</c> or nested inside another transaction.
    /// </summary>
    public T Transaction<T>(string name, Func<T> body)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Transaction name must not be empty.", nameof(name));
        }

        if (body is null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        if (!_inApply)
        {
            throw new InvalidOperationException("WriteContext.Transaction may only be called during Apply, never during Plan.");
        }

        if (_inTransaction)
        {
            throw new InvalidOperationException("Nested transactions are not allowed inside WriteContext.Transaction.");
        }

        if (_host is not null)
        {
            _inTransaction = true;
            try
            {
                T hostResult = _host.RunTransaction(name, _configureTransaction, body);
                CommittedTransactionCount++;
                return hostResult;
            }
            finally
            {
                _inTransaction = false;
            }
        }

        return ExecuteLocalTransaction(name, additionalConfigure: null, body);
    }

    private T ExecuteLocalTransaction<T>(string name, Action<Transaction>? additionalConfigure, Func<T> body)
    {
        Document document = Document.Document;
        if (document.IsModifiable)
        {
            throw new InvalidOperationException("A Revit transaction is already open on this document outside WriteContext.Transaction.");
        }

        CancellationToken.ThrowIfCancellationRequested();

        _inTransaction = true;
        try
        {
            var failureHandler = new BimproxyFailureHandler();
            using var transaction = new Transaction(document, name);
            if (transaction.Start() != TransactionStatus.Started)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused to start a transaction.",
                    "Check that the document is editable and not in an active Revit command, then retry.");
            }

            ReachedTransaction = true;
            failureHandler.AttachTo(transaction);
            _configureTransaction(transaction);
            additionalConfigure?.Invoke(transaction);
            try
            {
                T result = body();
                _dialogWatch?.ThrowIfDialogShown();
                CancellationToken.ThrowIfCancellationRequested();

                TransactionStatus commitStatus = transaction.Commit();
                _dialogWatch?.ThrowIfDialogShown();

                foreach (RevitFailureRecord handled in failureHandler.HandledWarnings)
                {
                    RaisedFailures.Add(new LastWriteFailure(handled.Severity, Handled: true, handled.Description, handled.ElementIds, BatchStep));
                }

                foreach (RevitFailureRecord blocking in failureHandler.BlockingFailures)
                {
                    RaisedFailures.Add(new LastWriteFailure(blocking.Severity, Handled: false, blocking.Description, blocking.ElementIds, BatchStep));
                }

                if (failureHandler.BlockingFailures.Count > 0)
                {
                    throw FailureClassifier.CreateBlockingException(
                        failureHandler.BlockingFailures,
                        WorksharingCheck.OwnedByOtherFailureIds,
                        WorksharingCheck.OutOfDateFailureIds);
                }

                if (commitStatus != TransactionStatus.Committed)
                {
                    throw new BimproxyException(
                        ErrorCodes.RevitFailure,
                        "Revit rolled back the transaction during commit.",
                        "Inspect the error details or check the model constraints before retrying.");
                }

                foreach (RevitFailureRecord warning in failureHandler.HandledWarnings)
                {
                    // The description comes from Revit and may embed an element or family name: filtered as free text.
                    string filteredDescription = Egress.FilterFreeText(warning.Description);
                    WarnPrefiltered(
                        FailureClassifier.RevitWarningCode,
                        FailureClassifier.FormatWarningMessage(filteredDescription, warning.ElementIds));
                }

                CommittedTransactionCount++;
                return result;
            }
            catch
            {
                if (transaction.GetStatus() == TransactionStatus.Started)
                {
                    _ = transaction.RollBack();
                }

                throw;
            }
        }
        finally
        {
            _inTransaction = false;
        }
    }

    /// <summary>
    /// Counts the transactions that a script committed on its own (<c>execute_csharp</c> in write mode, ADR 0027): they are not
    /// opened through <see cref="Transaction(string, Action)"/>, so the pipeline would otherwise see no commit and roll the
    /// whole group back.
    /// </summary>
    internal void NoteTransactionsCommittedByScript() => CommittedTransactionCount++;

    internal void BeginApply() => _inApply = true;

    internal void EndApply() => _inApply = false;

    internal void PruneUndoOperations(Func<UndoOperation, bool> keep)
    {
        for (int i = _undoOperations.Count - 1; i >= 0; i--)
        {
            if (!keep(_undoOperations[i]))
            {
                _undoOperations.RemoveAt(i);
            }
        }
    }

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

/// <summary>Reads the worksharing status of elements (Revit side of <see cref="ElementOwnership"/>).</summary>
internal static class WorksharingCheck
{
    private static long _statusReads;

#if DEBUG
    /// <summary>Set only by the Debug dev method (never by product code)</summary>
    internal static volatile bool Disabled;

    /// <summary>Gets a value indicating whether the pre-check is switched off (Debug builds only).</summary>
    internal static bool IsDisabled => Disabled;
#else
    /// <summary>Gets a value indicating whether the pre-check is switched off: never in a Release build.</summary>
    internal static bool IsDisabled => false;
#endif

    /// <summary>Revit failure definitions meaning "borrowed by another user".</summary>
    internal static readonly IReadOnlyCollection<Guid> OwnedByOtherFailureIds = [BuiltInFailures.EditingFailures.OwnedByOther.Guid];

    /// <summary>Revit failure definitions meaning "reload latest first".</summary>
    internal static readonly IReadOnlyCollection<Guid> OutOfDateFailureIds =
    [
        BuiltInFailures.EditingFailures.OwnElementsOutOfDate.Guid,
        BuiltInFailures.EditingFailures.OutOfDateElements.Guid,
    ];

    /// <summary>Gets how many element statuses were read since the add-in started.</summary>
    internal static long StatusReads => Interlocked.Read(ref _statusReads);

    internal static ElementEditStatus Read(Document doc, ElementId id)
    {
        _ = Interlocked.Increment(ref _statusReads);

        // Both read a locally cached value (see their remarks), so they cost no round trip to central.
        CheckoutStatus checkout = WorksharingUtils.GetCheckoutStatus(doc, id, out string owner);
        ModelUpdatesStatus updates = WorksharingUtils.GetModelUpdatesStatus(doc, id);

        OwnershipKind kind = checkout switch
        {
            CheckoutStatus.OwnedByOtherUser => OwnershipKind.OwnedByOtherUser,
            CheckoutStatus.OwnedByCurrentUser => OwnershipKind.OwnedByCurrentUser,
            _ => OwnershipKind.NotOwned,
        };
        CentralUpdateKind update = updates switch
        {
            ModelUpdatesStatus.UpdatedInCentral => CentralUpdateKind.UpdatedInCentral,
            ModelUpdatesStatus.DeletedInCentral => CentralUpdateKind.DeletedInCentral,
            _ => CentralUpdateKind.Current,
        };
        return new ElementEditStatus(RevitElements.ToInt64(id), kind, string.IsNullOrWhiteSpace(owner) ? null : owner, update);
    }
}
