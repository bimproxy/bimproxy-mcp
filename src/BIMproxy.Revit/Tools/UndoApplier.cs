// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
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
    private readonly ElementParameterResolver _parameterResolver;
    private readonly PendingChanges _pending;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="undoStore">Undo record store.</param>
    /// <param name="versions">Document change tracker.</param>
    /// <param name="parameterResolver">Parameter resolver for restoring parameter values.</param>
    /// <param name="pending">The set of the AI's writes that the user has not kept yet.</param>
    public UndoApplier(IUndoStore undoStore, ModelVersionTracker versions, ElementParameterResolver parameterResolver, PendingChanges pending)
    {
        _pending = pending ?? throw new ArgumentNullException(nameof(pending));
        _undoStore = undoStore ?? throw new ArgumentNullException(nameof(undoStore));
        _versions = versions ?? throw new ArgumentNullException(nameof(versions));
        _parameterResolver = parameterResolver ?? throw new ArgumentNullException(nameof(parameterResolver));
    }

    /// <summary>
    /// Returns true for a change entry made only by BIMproxy undo groups (<c>BIMproxy: undo #&lt;id&gt;</c>) or by BIMproxy
    /// actions that were undone since (<c>BIMproxy: &lt;tool&gt; #&lt;id&gt;</c> with an undone record): their changes cancel out.
    /// </summary>
    /// <param name="transactionNames">Transaction names of one change entry.</param>
    /// <returns>True when the entry is ignored by the conflict check.</returns>
    private bool IsCancelledBimproxyEntry(IReadOnlyList<string> transactionNames) =>
        UndoEntryRules.IsIgnorableEntry(transactionNames, EmptyCallIds, IsUndoneCall);

    private static readonly HashSet<string> EmptyCallIds = new(StringComparer.Ordinal);

    private bool IsUndoneCall(string callId) => _undoStore.TryGet(callId) is { IsUndone: true };

    /// <summary>
    /// Validates that <paramref name="targetCallId"/> can be undone without conflicts on <paramref name="document"/>,
    /// returning the validated <see cref="UndoRecord"/> or throwing <see cref="ErrorCodes.UndoConflict"/>.
    /// </summary>
    /// <param name="document">Target Revit document.</param>
    /// <param name="targetCallId">Original write call id.</param>
    /// <returns>The validated undo record.</returns>
    public UndoRecord ValidateOrThrow(ResolvedDocument document, string targetCallId) =>
        ValidateOrThrow(document, targetCallId, EmptyCallIds);

    /// <summary>
    /// Validates every action of the pending set of <paramref name="document"/>, so that all of them can be undone together:
    /// the changes made by the later actions of the same set are not conflicts (ADR 0032, section 3). Throws
    /// <see cref="ErrorCodes.UndoConflict"/> for the first action that cannot be undone, before anything is changed.
    /// </summary>
    /// <param name="document">Target Revit document.</param>
    /// <returns>The validated records, oldest first.</returns>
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
    /// Applies the inverse operations of <paramref name="records"/> from the newest to the oldest, inside the transaction group of
    /// <paramref name="context"/>. An exception leaves the method and the pipeline rolls the group back.
    /// </summary>
    /// <typeparam name="TRequest">Write request type.</typeparam>
    /// <param name="context">Active write context.</param>
    /// <param name="records">Validated records, oldest first.</param>
    /// <returns>Totals of deleted created elements and restored values.</returns>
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
    /// <param name="documentId">Document id.</param>
    /// <param name="undoCallId">Call id of the undo call.</param>
    /// <returns>True when every record was marked.</returns>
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
    /// <typeparam name="TRequest">Write request type.</typeparam>
    /// <param name="context">Active write context.</param>
    /// <param name="record">Validated undo record.</param>
    /// <returns>Counts of deleted created elements and restored values.</returns>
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

        return context.Transaction("BIMproxy: undo #" + record.CallId, () =>
        {
            int restoredCount = 0;

            // 0. Names and sheet numbers must stay unique: when several are restored (a swap, a renumbering), move them
            //    to temporary values first so that no intermediate state repeats a value.
            MoveUniqueValuesAside(document, record);

            // 1. Restore modified values in reverse order so multi-step edits return to the initial state.
            for (int i = record.Operations.Count - 1; i >= 0; i--)
            {
                UndoOperation op = record.Operations[i];
                Element? element = ResolveElement(document, op.UniqueId, op.ElementId);
                if (element is null)
                {
                    throw new BimproxyException(
                        ErrorCodes.UndoConflict,
                        "One of the elements modified by this action no longer exists in the document.",
                        UndoConflictEvaluator.CtrlZHint,
                        ErrorDetails.Technical(("elementId", op.ElementId.ToString(CultureInfo.InvariantCulture))));
                }

                ApplySingleOperation(document, element, op, context.Warn);

                // Dissolving a group or an assembly deletes that element: it cannot be recorded as modified.
                if (element.IsValidObject)
                {
                    context.RecordModified(element);
                }

                restoredCount++;
            }

            // 2. Delete elements created by the original action, once Revit has shown that nothing else goes with them.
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

                    // Creating a level or a view also adds internal dependents (crop region, view extents...)
                    // that Revit refuses to delete on their own: they go away with their owner.
                    // DocumentValidation.CanDeleteElement: since Revit 2014.
                    if (DocumentValidation.CanDeleteElement(document, element.Id))
                    {
                        idsToDelete.Add(element.Id);
                    }
                }

                int skipped = missing + resolvedCreated.Count;
                if (idsToDelete.Count > 0)
                {
                    // A dissolved group or assembly is only gone once Revit has regenerated: the preview must see the dissolved state.
                    if (record.Operations.Any(static op => op.Kind == UndoOperationKind.DissolveContainer))
                    {
                        document.Regenerate();
                    }

                    ThrowWhenElementsOutsideTheRecordWouldGo(
                        document,
                        record,
                        idsToDelete,
                        PreviewDelete(document, idsToDelete),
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
    }

    /// <summary>Marks <paramref name="targetCallId"/> as undone in the store.</summary>
    /// <param name="targetCallId">Original write call id.</param>
    /// <param name="undoCallId">Call id of the undo call.</param>
    /// <returns>True when the record changed to undone; false when it was not found or already undone.</returns>
    public bool MarkUndone(string targetCallId, string undoCallId) =>
        _undoStore.TryMarkUndone(targetCallId, undoCallId, DateTimeOffset.UtcNow);

    /// <summary>
    /// Counts what deleting the elements created by <paramref name="record"/> would delete, without changing the model
    /// (<c>Element.GetDependentElements</c>: since Revit 2018.1). The plan of <c>undo_action</c> uses it so that the thresholds see
    /// the real total, and so that an undo that would take other elements with it is refused before anything is applied.
    /// </summary>
    /// <param name="document">Document.</param>
    /// <param name="record">Undo record.</param>
    /// <returns>Total number of elements that would go, how many of them the action did not create, and how many created elements are not themselves dependents of another created element.</returns>
    public static (int Total, int OutsideRecord, int Independent) CountCascade(Document document, UndoRecord record)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (record is null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        var created = new HashSet<ElementId>();
        foreach (UndoCreatedElement entry in record.CreatedElements)
        {
            if (ResolveElement(document, entry.UniqueId, entry.ElementId) is { } element)
            {
                _ = created.Add(element.Id);
            }
        }

        // A group or an assembly is dissolved before anything is deleted: its members stay and do not go with it.
        var dissolved = new HashSet<long>();
        foreach (UndoOperation operation in record.Operations)
        {
            if (operation.Kind == UndoOperationKind.DissolveContainer)
            {
                _ = dissolved.Add(operation.ElementId);
            }
        }

        // Group.GetMemberIds, AssemblyInstance.GetMemberIds: old API (no <since> in the 2027 reference).
        var staying = new HashSet<ElementId>();
        foreach (ElementId id in created)
        {
            if (!dissolved.Contains(RevitElements.ToInt64(id)))
            {
                continue;
            }

            ICollection<ElementId>? members = document.GetElement(id) switch
            {
                Group group => group.GetMemberIds(),
                AssemblyInstance assembly => assembly.GetMemberIds(),
                _ => null,
            };
            foreach (ElementId member in members ?? [])
            {
                _ = staying.Add(member);
            }

            // What hangs on the container itself (its members' copies, in-group elements) is released by the dissolve too.
            foreach (ElementId dependent in document.GetElement(id).GetDependentElements(null))
            {
                if (dependent != id && !created.Contains(dependent))
                {
                    _ = staying.Add(dependent);
                }
            }
        }

        var all = new HashSet<ElementId>(created);
        var createdDependents = new HashSet<ElementId>();
        foreach (ElementId id in created)
        {
            if (document.GetElement(id) is not { } element || dissolved.Contains(RevitElements.ToInt64(id)))
            {
                continue;
            }

            foreach (ElementId dependent in element.GetDependentElements(null))
            {
                if (staying.Contains(dependent))
                {
                    continue;
                }

                _ = all.Add(dependent);
                if (dependent != id && created.Contains(dependent))
                {
                    _ = createdDependents.Add(dependent);
                }
            }
        }

        var owned = new HashSet<long>(record.CreatedElements.Select(static c => c.ElementId));
        int outside = all.Count(id => !created.Contains(id) && !owned.Contains(RevitElements.ToInt64(id)));
        return (all.Count, outside, Math.Max(created.Count > 0 ? 1 : 0, created.Count - createdDependents.Count));
    }

    /// <summary>Refuses the undo when deleting the created elements would also delete elements that the action did not create.</summary>
    /// <param name="record">Undo record.</param>
    /// <param name="outsideRecord">Number of elements outside the record that would be deleted.</param>
    /// <param name="total">Total number of elements that would be deleted.</param>
    /// <param name="sample">Optional technical sample of the elements outside the record (built-in category and id).</param>
    public static void ThrowIfOutsideRecord(UndoRecord record, int outsideRecord, int total, string? sample = null)
    {
        if (outsideRecord <= 0)
        {
            return;
        }

        throw new BimproxyException(
            ErrorCodes.UndoConflict,
            string.Format(
                CultureInfo.InvariantCulture,
                "Undoing this action would also delete {0} element(s) that it did not create ({1} in total, for example elements placed on or attached to what it created); automatic undo was refused to prevent data loss. Use native Ctrl+Z in Revit.",
                outsideRecord,
                total),
            UndoConflictEvaluator.CtrlZHint,
            ErrorDetails.Technical(
                ("callId", record.CallId),
                ("reason", "dependents_outside_record"),
                ("createdByAction", record.CreatedElements.Count.ToString(CultureInfo.InvariantCulture)),
                ("outsideRecordCount", outsideRecord.ToString(CultureInfo.InvariantCulture)),
                ("totalDeletedCount", total.ToString(CultureInfo.InvariantCulture)),
                ("outsideSample", sample ?? string.Empty)));
    }

    /// <summary>
    /// Deletes <paramref name="ids"/> inside a sub-transaction that is rolled back, to learn which elements Revit would delete
    /// with them (<c>Document.Delete</c> returns the cascade). <c>SubTransaction</c>: since Revit 2010.
    /// </summary>
    private static ICollection<ElementId> PreviewDelete(Document document, ICollection<ElementId> ids)
    {
        using var preview = new SubTransaction(document);
        if (preview.Start() != TransactionStatus.Started)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to start a sub-transaction to check what the undo would delete.",
                UndoConflictEvaluator.CtrlZHint);
        }

        try
        {
            return document.Delete(ids);
        }
        finally
        {
            if (preview.GetStatus() == TransactionStatus.Started)
            {
                _ = preview.RollBack();
            }
        }
    }

    /// <summary>Ids of the elements added by any change after the action was committed; null when the history is not available.</summary>
    private HashSet<long>? GetAddedSinceCommit(ResolvedDocument document, UndoRecord record)
    {
        if (!ModelVersionToken.TryParse(record.PostModelVersion, out ModelVersionToken postToken)
            || !_versions.TryGetChangesSince(document, postToken, IsCancelledBimproxyEntry, out MergedChanges merged, out _))
        {
            return null;
        }

        return [.. merged.Added];
    }

    private static void ThrowWhenElementsOutsideTheRecordWouldGo(
        Document document,
        UndoRecord record,
        ICollection<ElementId> toDelete,
        ICollection<ElementId> cascade,
        HashSet<long>? addedSince)
    {
        var owned = new HashSet<long>(record.CreatedElements.Select(static c => c.ElementId));
        foreach (ElementId id in toDelete)
        {
            _ = owned.Add(RevitElements.ToInt64(id));
        }

        // What the action itself added without recording it (the internals of a loaded family, for example) goes with the
        // created elements and is not a loss. What is refused: elements that existed before the action (smaller id than any
        // element it created, and that have a category: the internals of an element, such as those of an area or a family,
        // have none) and elements added after it (placed on or attached to what it created). Without the history,
        // everything outside the record is refused.
        long firstCreated = record.CreatedElements.Count > 0 ? record.CreatedElements.Min(static c => c.ElementId) : long.MaxValue;
        List<ElementId> outsideIds = cascade
            .Where(id =>
            {
                long value = RevitElements.ToInt64(id);
                return !owned.Contains(value)
                    && (addedSince is null
                        || addedSince.Contains(value)
                        || (value < firstCreated && document.GetElement(id)?.Category is not null));
            })
            .ToList();

        // A short sample (built-in category and id, never a name) tells which kind of element would go.
        string sample = string.Join(
            ", ",
            outsideIds.Take(8).Select(id =>
                (document.GetElement(id)?.Category?.BuiltInCategory.ToString() ?? "none")
                + "#" + RevitElements.ToInt64(id).ToString(CultureInfo.InvariantCulture)));
        ThrowIfOutsideRecord(record, outsideIds.Count, cascade.Count, sample);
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

    private static Element? ResolveElement(Document document, string uniqueId, long elementId)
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

    private void ApplySingleOperation(Document document, Element element, UndoOperation op, Action<string, string> warn)
    {
        switch (op.Kind)
        {
            case UndoOperationKind.SetElementName:
                if (op.StringValue is not null)
                {
                    element.Name = op.StringValue;
                }

                break;

            case UndoOperationKind.SetLevelElevation:
                if (element is Level level && op.DoubleValue is { } elevation)
                {
                    level.Elevation = elevation;
                }

                break;

            case UndoOperationKind.SetLocationLine:
                if (element.Location is LocationCurve locationCurve && op.PointA is { Length: 3 } a && op.PointB is { Length: 3 } b)
                {
                    locationCurve.Curve = Line.CreateBound(new XYZ(a[0], a[1], a[2]), new XYZ(b[0], b[1], b[2]));
                }

                break;

            case UndoOperationKind.SetLocationPoint:
                if (element.Location is LocationPoint locationPoint && op.PointA is { Length: 3 } pt)
                {
                    locationPoint.Point = new XYZ(pt[0], pt[1], pt[2]);
                }

                break;

            case UndoOperationKind.SetTypeId:
                if (op.ElementIdValue is { } typeId && typeId > 0)
                {
                    _ = element.ChangeTypeId(new ElementId(typeId));
                }

                break;

            case UndoOperationKind.FlipWall:
                if (element is Wall wall)
                {
                    wall.Flip();
                }

                break;

            case UndoOperationKind.FlipInstanceFacing:
                if (element is FamilyInstance facingInstance)
                {
                    _ = facingInstance.flipFacing();
                }

                break;

            case UndoOperationKind.FlipInstanceHand:
                if (element is FamilyInstance handInstance)
                {
                    _ = handInstance.flipHand();
                }

                break;

            case UndoOperationKind.SetViewTemplateId:
                if (element is View templateView && op.ElementIdValue is { } templateId)
                {
                    templateView.ViewTemplateId = templateId < 0 ? ElementId.InvalidElementId : new ElementId(templateId);
                }

                break;

            case UndoOperationKind.SetViewScale:
                if (element is View scaleView && op.IntValue is { } scale)
                {
                    scaleView.Scale = scale;
                }

                break;

            case UndoOperationKind.SetParameter:
                RestoreParameter(document, element, op, warn);
                break;

            case UndoOperationKind.RestoreViewGraphics:
                if (op.ParameterKey is { } key && op.StringValue is { } state)
                {
                    Commands.Views.ViewGraphicsSupport.Restore(document, element, key, state);
                }

                break;

            case UndoOperationKind.TransformElements:
                if (op.ParameterKey is not null)
                {
                    Commands.Elements.ElementTransformSupport.Undo(document, op);
                }

                break;

            case UndoOperationKind.SetPinned:
                // Element.Pinned: since Revit 2015.
                if (op.IntValue is { } pinned)
                {
                    element.Pinned = pinned != 0;
                }

                break;

            case UndoOperationKind.JoinGeometry:
                if (op.ElementIdValue is { } otherId && op.IntValue is { } action && document.GetElement(new ElementId(otherId)) is { } other)
                {
                    Commands.Elements.ElementJoinSupport.Undo(document, element, other, action);
                }

                break;

            case UndoOperationKind.RestoreRevisions:
                Commands.Annotation.RevisionSupport.Undo(element, op);
                break;

            case UndoOperationKind.RestoreMaterial:
                Commands.Materials.MaterialSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestoreParameterDefinition:
                Commands.Parameters.ParameterDefinitionSupport.Undo(document, element, op, _parameterResolver);
                break;

            case UndoOperationKind.RestoreScheduleDefinition:
                Commands.Schedules.ScheduleDefinitionSupport.Undo(element, op);
                break;

            case UndoOperationKind.DissolveContainer:
                Commands.Elements.ManageGroupsHandler.Undo(element, op);
                break;

            case UndoOperationKind.RestoreMepConnectivity:
                Commands.Mep.MepSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestoreStructuralLoad:
                Commands.Structural.StructuralLoadSupport.Undo(element, op);
                break;

            case UndoOperationKind.RestoreLineStyle:
                Commands.Annotation.LineStyleSupport.Undo(document, element, op);
                break;
        }
    }

    private void RestoreParameter(Document document, Element element, UndoOperation op, Action<string, string> warn)
    {
        if (string.IsNullOrWhiteSpace(op.ParameterKey))
        {
            return;
        }

        Element target = element;
        ElementType? elementType = null;
        if (op.IsTypeParameter)
        {
            if (element is ElementType existingType)
            {
                target = existingType;
            }
            else
            {
                ElementId typeId = element.GetTypeId();
                elementType = typeId != ElementId.InvalidElementId ? document.GetElement(typeId) as ElementType : null;
                if (elementType is null)
                {
                    throw new BimproxyException(
                        ErrorCodes.UndoConflict,
                        "Cannot restore type parameter because the element type is missing.",
                        UndoConflictEvaluator.CtrlZHint);
                }

                target = elementType;
            }
        }

        List<ParameterSlot> resolved = _parameterResolver.ResolveRequested(target, elementType: null, [op.ParameterKey!]);
        Parameter parameter = resolved[0].Parameter;
        if (parameter.IsReadOnly)
        {
            throw new BimproxyException(
                ErrorCodes.UndoConflict,
                "Cannot restore parameter '" + op.ParameterKey + "' because it is now read-only.",
                UndoConflictEvaluator.CtrlZHint);
        }

        if (op.ValueKind == UndoValueKind.Unset)
        {
            RestoreUnsetParameter(parameter, op, warn);
            return;
        }

        bool ok = op.ValueKind switch
        {
            UndoValueKind.Text => parameter.Set(op.StringValue ?? string.Empty),
            UndoValueKind.WholeNumber when op.IntValue is { } iv => parameter.Set(iv),
            UndoValueKind.RealNumber when op.DoubleValue is { } dv => parameter.Set(dv),
            UndoValueKind.ElementId when op.ElementIdValue is { } idv => parameter.Set(idv < 0 ? ElementId.InvalidElementId : new ElementId(idv)),
            _ => false,
        };

        if (!ok)
        {
            throw new BimproxyException(
                ErrorCodes.UndoConflict,
                "Revit refused to restore the previous value of parameter '" + op.ParameterKey + "'.",
                UndoConflictEvaluator.CtrlZHint);
        }
    }

    /// <summary>
    /// Brings a parameter that had no value back to that state: <c>Parameter.ClearValue</c> (since Revit 2020) works for shared
    /// parameters that hide when they have no value. A text parameter is set to the empty text (a user cannot tell the difference).
    /// Any other parameter keeps its value: the restore is skipped and a warning says so.
    /// </summary>
    private static void RestoreUnsetParameter(Parameter parameter, UndoOperation op, Action<string, string> warn)
    {
        if (parameter.IsShared)
        {
            try
            {
                if (parameter.ClearValue())
                {
                    return;
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // Not a parameter that hides when it has no value: handled below with a warning, never silently.
            }
        }

        if (parameter.StorageType == StorageType.String && parameter.Set(string.Empty))
        {
            return;
        }

        warn(
            "undo_partial",
            "Parameter '" + op.ParameterKey + "' had no value before the action and Revit cannot clear it again; its new value was kept (the undo is partial).");
    }
}

/// <summary>
/// Dispatches user-initiated History "Undo" button clicks through <see cref="ToolDispatcher"/> so the undo runs
/// on Revit's main thread, obeys the full write pipeline, and is recorded in the audit journal.
/// </summary>
public sealed class UndoActionRunner : IUndoActionRunner
{
    private readonly ToolDispatcher _dispatcher;
    private readonly IUndoStore _undoStore;
    private readonly ApprovalStateMachine? _approvals;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="dispatcher">Tool dispatcher.</param>
    /// <param name="undoStore">Undo record store.</param>
    /// <param name="approvals">Approval state: the click on Undo is the user's approval, so it never waits for another one.</param>
    public UndoActionRunner(ToolDispatcher dispatcher, IUndoStore undoStore, ApprovalStateMachine? approvals = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _undoStore = undoStore ?? throw new ArgumentNullException(nameof(undoStore));
        _approvals = approvals;
    }

    /// <inheritdoc />
    public async Task<UndoUiOutcome> UndoAsync(string callId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            return new UndoUiOutcome(false, ErrorCodes.InvalidArguments, "Missing call id.");
        }

        UndoRecord? record = _undoStore.TryGet(callId);

        // The user clicked Undo in the BIMproxy window: that click is the confirmation (and the approval when "Approve in Revit"
        // mode is on), so the call never fails with confirmation_required.
        var argsObj = new Dictionary<string, object?>
        {
            ["callId"] = callId,
            ["confirm"] = true,
        };
        if (record is not null && !string.IsNullOrEmpty(record.DocumentId))
        {
            argsObj["documentId"] = record.DocumentId;
        }

        return await DispatchAsync(argsObj, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<UndoUiOutcome> UndoPendingAsync(string documentId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return new UndoUiOutcome(false, ErrorCodes.InvalidArguments, "Missing document id.");
        }

        // Same path as the undo of one action: the click on Undo all is the confirmation and the approval.
        var argsObj = new Dictionary<string, object?>
        {
            ["scope"] = UndoScopes.Pending,
            ["confirm"] = true,
            ["documentId"] = documentId,
        };
        return await DispatchAsync(argsObj, cancellationToken).ConfigureAwait(false);
    }

    private async Task<UndoUiOutcome> DispatchAsync(Dictionary<string, object?> argsObj, CancellationToken cancellationToken)
    {
        JsonElement argsJson;
        using (JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(argsObj)))
        {
            argsJson = doc.RootElement.Clone();
        }

        string undoCallId = "ui-undo-" + Guid.NewGuid().ToString("N");
        _approvals?.GrantUserInitiated(undoCallId, UndoActionTool.Name);
        var call = new ToolCallParams(UndoActionTool.Name, argsJson, undoCallId, "BIMproxy UI");
        ToolCallResult result = await _dispatcher.CallAsync(call, cancellationToken).ConfigureAwait(false);
        if (!result.IsError)
        {
            return new UndoUiOutcome(true);
        }

        string? errorCode = null;
        string? message = null;
        if (result.Content.Count > 0 && !string.IsNullOrEmpty(result.Content[0].Text))
        {
            try
            {
                using JsonDocument errDoc = JsonDocument.Parse(result.Content[0].Text!);
                if (errDoc.RootElement.TryGetProperty("error", out JsonElement err))
                {
                    if (err.TryGetProperty("code", out JsonElement codeEl))
                    {
                        errorCode = codeEl.GetString();
                    }

                    if (err.TryGetProperty("message", out JsonElement msgEl))
                    {
                        message = msgEl.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                // Best-effort parsing of structured error message for UI display.
            }
        }

        return new UndoUiOutcome(false, errorCode ?? ErrorCodes.UndoConflict, message);
    }
}
