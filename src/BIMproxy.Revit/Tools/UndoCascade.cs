// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Tools;

/// <summary>What deleting the elements created by an action would delete with them, checked before an undo.</summary>
internal static class UndoCascade
{
    /// <summary>Counts what deleting the elements created by <paramref name="record"/> would delete.</summary>
    public static (int Total, int OutsideRecord, int Independent) Count(Document document, UndoRecord record)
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
            if (UndoApplier.ResolveElement(document, entry.UniqueId, entry.ElementId) is { } element)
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

        // Revit 2027+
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

    /// <summary>
    /// Refuses the undo when deleting the created elements would also delete elements that the action did not create.
    /// </summary>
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
    public static ICollection<ElementId> PreviewDelete(Document document, ICollection<ElementId> ids)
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

    public static void ThrowWhenElementsOutsideTheRecordWouldGo(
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
        // created elements and is not a loss.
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
}
