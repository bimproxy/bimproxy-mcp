// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Parameters;

namespace BIMproxy.Revit.Tools;

/// <summary>
/// Validates and applies inverse operations from an <see cref="UndoRecord"/> using documented Revit APIs only
/// (docs/adr/0008-undo-strategy.md, docs/adr/0020-write-pipeline.md §7).
/// </summary>
public sealed class UndoApplier
{
    private readonly IUndoStore _undoStore;
    private readonly ModelVersionTracker _versions;
    private readonly UndoOperationApplier _operations;
    private readonly PendingChanges _pending;

    /// <summary>Initializes a new instance.</summary>
    public UndoApplier(IUndoStore undoStore, ModelVersionTracker versions, ElementParameterResolver parameterResolver, PendingChanges pending)
    {
        _pending = pending ?? throw new ArgumentNullException(nameof(pending));
        _undoStore = undoStore ?? throw new ArgumentNullException(nameof(undoStore));
        _versions = versions ?? throw new ArgumentNullException(nameof(versions));
        _operations = new UndoOperationApplier(parameterResolver ?? throw new ArgumentNullException(nameof(parameterResolver)));
    }

    /// <summary>
    /// Returns true for a change entry made only by BIMproxy undo groups (<c>BIMproxy: undo #&lt;id&gt;</c>) or by BIMproxy
    /// actions that were undone since (<c>BIMproxy: &lt;tool&gt; #&lt;id&gt;</c> with an undone record): their changes cancel
    /// out.
    /// </summary>
    private bool IsCancelledBimproxyEntry(IReadOnlyList<string> transactionNames) =>
        UndoEntryRules.IsIgnorableEntry(transactionNames, EmptyCallIds, IsUndoneCall);

    private static readonly HashSet<string> EmptyCallIds = new(StringComparer.Ordinal);

    private bool IsUndoneCall(string callId) => _undoStore.TryGet(callId) is { IsUndone: true };

    /// <summary>
    /// Validates that <paramref name="targetCallId"/> can be undone without conflicts on <paramref name="document"/>,
    /// returning the validated <see cref="UndoRecord"/> or throwing <see cref="ErrorCodes.UndoConflict"/>.
    /// </summary>
    public UndoRecord ValidateOrThrow(ResolvedDocument document, string targetCallId) =>
        ValidateOrThrow(document, targetCallId, EmptyCallIds);

    /// <summary>Validates every action of the pending set of <paramref name="document"/>.</summary>
    public IReadOnlyList<UndoRecord> ValidatePendingOrThrow(ResolvedDocument document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        IReadOnlyList<PendingEntry> entries = _pending.GetEntries(document.Id);
        if (entries.Count == 0)
        {
            throw PendingRefusal("nothing_pending", "No change of the AI is pending in this document: nothing to undo together.", null);
        }

        foreach (PendingEntry entry in entries)
        {
            if (entry.HasDeletions)
            {
                throw PendingRefusal(
                    "contains_deletions",
                    "Action #" + entry.CallId + " deleted elements, which cannot be restored by inverse operations; the pending changes cannot be undone together.",
                    entry.CallId);
            }

            if (!entry.HasUndoRecord)
            {
                throw PendingRefusal(
                    "not_undoable",
                    "Action #" + entry.CallId + " has no undo record; the pending changes cannot be undone together.",
                    entry.CallId);
            }
        }

        var records = new List<UndoRecord>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            // What the later actions of the set changed is not a conflict for this one.
            var later = new HashSet<string>(StringComparer.Ordinal);
            for (int j = i + 1; j < entries.Count; j++)
            {
                _ = later.Add(entries[j].CallId);
            }

            records.Add(ValidateOrThrow(document, entries[i].CallId, later));
        }

        return records;
    }

    /// <summary>
    /// Applies the inverse operations of <paramref name="records"/> from the newest to the oldest, inside the transaction
    /// group of <paramref name="context"/>. An exception leaves the method and the pipeline rolls the group back.
    /// </summary>
    public (int DeletedCreatedCount, int RestoredValueCount) ApplyInversePending<TRequest>(
        WriteContext<TRequest> context,
        IReadOnlyList<UndoRecord> records)
        where TRequest : Contracts.Requests.WriteRequest
    {
        int deleted = 0;
        int restored = 0;
        for (int i = records.Count - 1; i >= 0; i--)
        {
            (int d, int r) = ApplyInverse(context, records[i]);
            deleted += d;
            restored += r;
        }

        return (deleted, restored);
    }

    /// <summary>Empties the pending set of <paramref name="documentId"/> and marks each of its actions as undone.</summary>
    public bool MarkPendingUndone(string documentId, string undoCallId)
    {
        IReadOnlyList<PendingEntry> entries = _pending.GetEntries(documentId);
        _pending.Drop(documentId);
        bool all = true;
        foreach (PendingEntry entry in entries)
        {
            all &= MarkUndone(entry.CallId, undoCallId);
        }

        return all;
    }

    private static BimproxyException PendingRefusal(string reason, string message, string? callId)
    {
        var details = new List<(string Key, string Value)> { ("reason", reason) };
        if (callId is not null)
        {
            details.Add(("callId", callId));
        }

        return new BimproxyException(
            ErrorCodes.UndoConflict,
            message,
            UndoConflictEvaluator.CtrlZHint,
            ErrorDetails.Technical(details.ToArray()));
    }

    private UndoRecord ValidateOrThrow(ResolvedDocument document, string targetCallId, ISet<string> ignoredCallIds)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (string.IsNullOrWhiteSpace(targetCallId))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'callId' must not be empty.",
                "Pass the exact 'data.undo.callId' returned by the write action you want to undo.");
        }

        UndoRecord? record = _undoStore.TryGet(targetCallId);
        bool changesAvailable = false;
        MergedChanges? changesSinceCommit = null;

        if (record is not null
            && string.Equals(record.DocumentId, document.Id, StringComparison.Ordinal)
            && ModelVersionToken.TryParse(record.PostModelVersion, out ModelVersionToken postToken))
        {
            // Later BIMproxy actions that were undone, and their undo groups, cancel out: they are not conflicts.
            changesAvailable = _versions.TryGetChangesSince(
                document,
                postToken,
                names => UndoEntryRules.IsIgnorableEntry(names, ignoredCallIds, IsUndoneCall),
                out MergedChanges merged,
                out _);
            if (changesAvailable)
            {
                changesSinceCommit = merged;
            }
        }

        UndoConflictCheck check = UndoConflictEvaluator.Evaluate(
            record,
            document.Id,
            changesAvailable,
            changesSinceCommit,
            _versions.GetOpenGeneration(document));
        if (!check.CanUndo)
        {
            var detailPairs = new List<(string Key, string Value)>
            {
                ("callId", targetCallId),
                ("reason", check.ReasonCode ?? "unknown"),
            };

            if (check.ConflictingElementIds.Count > 0)
            {
                detailPairs.Add((
                    "conflictingElementIds",
                    string.Join(", ", check.ConflictingElementIds.Select(static id => id.ToString(CultureInfo.InvariantCulture)))));
            }

            throw new BimproxyException(
                ErrorCodes.UndoConflict,
                check.Message ?? "Automatic undo was refused due to a conflict.",
                UndoConflictEvaluator.CtrlZHint,
                ErrorDetails.Technical(detailPairs.ToArray()));
        }

        return record!;
    }

    /// <summary>
    /// Applies the inverse operations of <paramref name="record"/> inside <paramref name="context"/>'s transaction.
    /// </summary>
    public (int DeletedCreatedCount, int RestoredValueCount) ApplyInverse<TRequest>(
        WriteContext<TRequest> context,
        UndoRecord record)
        where TRequest : Contracts.Requests.WriteRequest
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (record is null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        Document document = context.Document.Document;

        // A sketch edit cannot start inside a transaction: the sketches go back first, each in its own edit.
        int sketchesRestored = RestoreSketches(context, document, record);

        (int, int) restored = context.Transaction("BIMproxy: undo #" + record.CallId, () =>
        {
            int restoredCount = 0;

            // Names and sheet numbers must stay unique: when several are restored (a swap, a renumbering)
            MoveUniqueValuesAside(document, record);

            // Restore modified values in reverse order so multi-step edits return to the initial state.
            for (int i = record.Operations.Count - 1; i >= 0; i--)
            {
                UndoOperation op = record.Operations[i];
                if (op.Kind == UndoOperationKind.RestoreSketch)
                {
                    continue;
                }

                Element? element = ResolveElement(document, op.UniqueId, op.ElementId);
                if (element is null)
                {
                    throw new BimproxyException(
                        ErrorCodes.UndoConflict,
                        "One of the elements modified by this action no longer exists in the document.",
                        UndoConflictEvaluator.CtrlZHint,
                        ErrorDetails.Technical(("elementId", op.ElementId.ToString(CultureInfo.InvariantCulture))));
                }

                if (op.Kind == UndoOperationKind.RecreateRoof)
                {
                    // The roof that replaced the old one is deleted with the created elements below; the old one is made again.
                    context.RecordCreated(Geometry.RoofReplacer.Recreate(document, op.StringValue ?? string.Empty));
                    restoredCount++;
                    continue;
                }

                _operations.Apply(document, element, op, context.Warn);

                // Dissolving a group or an assembly deletes that element: it cannot be recorded as modified.
                if (element.IsValidObject)
                {
                    context.RecordModified(element);
                }

                restoredCount++;
            }

            // Delete elements created by the original action, once Revit has shown that nothing else goes with them.
            int deletedCount = 0;
            if (record.CreatedElements.Count > 0)
            {
                var idsToDelete = new List<ElementId>(record.CreatedElements.Count);
                var resolvedCreated = new List<ElementId>(record.CreatedElements.Count);
                int missing = 0;
                foreach (UndoCreatedElement created in record.CreatedElements)
                {
                    Element? element = ResolveElement(document, created.UniqueId, created.ElementId);
                    if (element is null)
                    {
                        missing++;
                        continue;
                    }

                    resolvedCreated.Add(element.Id);

                    // Creating a level or a view also adds internal dependents (crop region, view extents...) that Revit
                    // refuses to delete on their own: they go away with their owner.
                    if (DocumentValidation.CanDeleteElement(document, element.Id))
                    {
                        idsToDelete.Add(element.Id);
                    }
                }

                int skipped = missing + resolvedCreated.Count;
                if (idsToDelete.Count > 0)
                {
                    // A dissolved group or assembly is only gone once Revit has regenerated.
                    if (record.Operations.Any(static op => op.Kind == UndoOperationKind.DissolveContainer))
                    {
                        document.Regenerate();
                    }

                    UndoCascade.ThrowWhenElementsOutsideTheRecordWouldGo(
                        document,
                        record,
                        idsToDelete,
                        UndoCascade.PreviewDelete(document, idsToDelete),
                        GetAddedSinceCommit(context.Document, record));
                    ICollection<ElementId> deleted = document.Delete(idsToDelete);
                    deletedCount = deleted.Count;

                    var deletedIds = new HashSet<ElementId>(deleted);
                    skipped = missing + resolvedCreated.Count(id => !deletedIds.Contains(id));
                }

                // Created elements that are still there are reported: the undo is then partial, never silently.
                if (skipped > 0)
                {
                    context.Warn(
                        "undo_partial",
                        skipped.ToString(CultureInfo.InvariantCulture)
                        + " element(s) created by the original action were not deleted (already gone, or Revit does not delete them on their own); the undo is partial.");
                }
            }

            return (deletedCount, restoredCount);
        });

        return (restored.Item1, restored.Item2 + sketchesRestored);
    }

    private static int RestoreSketches<TRequest>(WriteContext<TRequest> context, Document document, UndoRecord record)
        where TRequest : Contracts.Requests.WriteRequest
    {
        int restored = 0;
        for (int i = record.Operations.Count - 1; i >= 0; i--)
        {
            UndoOperation op = record.Operations[i];
            if (op.Kind != UndoOperationKind.RestoreSketch)
            {
                continue;
            }

            Element element = ResolveElement(document, op.UniqueId, op.ElementId)
                ?? throw new BimproxyException(
                    ErrorCodes.UndoConflict,
                    "One of the elements modified by this action no longer exists in the document.",
                    UndoConflictEvaluator.CtrlZHint,
                    ErrorDetails.Technical(("elementId", op.ElementId.ToString(CultureInfo.InvariantCulture))));
            Geometry.SketchWriter.Restore(context, element, op.StringValue ?? string.Empty);
            context.RecordModified(document.GetElement(element.Id));
            restored++;
        }

        return restored;
    }

    /// <summary>Marks <paramref name="targetCallId"/> as undone in the store.</summary>
    public bool MarkUndone(string targetCallId, string undoCallId) =>
        _undoStore.TryMarkUndone(targetCallId, undoCallId, DateTimeOffset.UtcNow);

    /// <summary>Ids of the elements added by any change after the action was committed.</summary>
    private HashSet<long>? GetAddedSinceCommit(ResolvedDocument document, UndoRecord record)
    {
        if (!ModelVersionToken.TryParse(record.PostModelVersion, out ModelVersionToken postToken)
            || !_versions.TryGetChangesSince(document, postToken, IsCancelledBimproxyEntry, out MergedChanges merged, out _))
        {
            return null;
        }

        return [.. merged.Added];
    }

    private static void MoveUniqueValuesAside(Document document, UndoRecord record)
    {
        List<UndoOperation> unique = record.Operations
            .Where(op => op.StringValue is not null
                && (op.Kind == UndoOperationKind.SetElementName
                    || (op.Kind == UndoOperationKind.SetParameter && string.Equals(op.ParameterKey, nameof(BuiltInParameter.SHEET_NUMBER), StringComparison.Ordinal))))
            .ToList();
        if (unique.Count < 2)
        {
            return;
        }

        foreach (UndoOperation op in unique)
        {
            Element? element = ResolveElement(document, op.UniqueId, op.ElementId);
            if (element is null)
            {
                continue;
            }

            string temporary = "bimproxy-undo-" + op.ElementId.ToString(CultureInfo.InvariantCulture);
            if (op.Kind == UndoOperationKind.SetElementName)
            {
                element.Name = temporary;
            }
            else
            {
                _ = element.get_Parameter(BuiltInParameter.SHEET_NUMBER)?.Set(temporary);
            }
        }
    }

    /// <summary>Finds an element of a record by unique id, then by id.</summary>
    internal static Element? ResolveElement(Document document, string uniqueId, long elementId)
    {
        if (!string.IsNullOrEmpty(uniqueId))
        {
            Element? byUniqueId = document.GetElement(uniqueId);
            if (byUniqueId is not null)
            {
                return byUniqueId;
            }
        }

        return elementId > 0 ? document.GetElement(new ElementId(elementId)) : null;
    }
}
