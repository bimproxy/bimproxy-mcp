// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Core.Writes;

/// <summary>Immutable snapshot of the elements and value changes collected during one write call.</summary>
/// <param name="Created">Elements created during the call, sorted by id.</param>
/// <param name="Modified">Elements modified during the call, sorted by id.</param>
/// <param name="Deleted">Elements deleted during the call, sorted by id.</param>
/// <param name="Changes">Net value changes, sorted by (elementId, field) and capped at <see cref="WriteChangeLog.MaxChanges"/>.</param>
/// <param name="TotalChanges">Total number of net value changes before capping.</param>
/// <param name="InternalCreated">
/// Internal elements (<see cref="InternalElementRules"/>) Revit created during the call. Never shown or counted; only the undo
/// record keeps them, so that undo behaves as before the filter.
/// </param>
public sealed record WriteChangeSnapshot(
    IReadOnlyList<ElementRef> Created,
    IReadOnlyList<ElementRef> Modified,
    IReadOnlyList<DeletedElement> Deleted,
    IReadOnlyList<ValueChange> Changes,
    int TotalChanges,
    IReadOnlyList<ElementRef>? InternalCreated = null);

/// <summary>
/// Pure accumulator of created/modified/deleted elements and before/after value changes for one write call
/// (docs/adr/0020-write-pipeline.md §8). Merges repeated changes on the same element and caps value changes at 200.
/// </summary>
public sealed class WriteChangeLog
{
    /// <summary>Maximum number of value change entries returned in a response.</summary>
    public const int MaxChanges = 200;

    private readonly Dictionary<long, ElementState> _elements = new();
    private readonly Dictionary<ChangeKey, ChangeEntry> _changes = new();
    private readonly Dictionary<long, ElementRef> _internalCreated = new();
    private readonly HashSet<long> _internalIds = new();
    private readonly HashSet<long> _explicit = new();
    private readonly int _maxChanges;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="maxChanges">Maximum number of value changes kept in a snapshot; defaults to <see cref="MaxChanges"/>.</param>
    public WriteChangeLog(int maxChanges = MaxChanges)
    {
        if (maxChanges < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChanges), "Maximum changes must be at least 1.");
        }

        _maxChanges = maxChanges;
    }

    /// <summary>Records an element created during the call.</summary>
    /// <param name="element">Reference of the created element.</param>
    public void RecordCreated(ElementRef element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        MarkExplicit(element.Id);
        RecordCreatedCore(element);
    }

    private void RecordCreatedCore(ElementRef element)
    {
        if (!_elements.TryGetValue(element.Id, out ElementState existing))
        {
            _elements[element.Id] = new ElementState(ElementLifecycle.Created, element);
        }
        else if (existing.Lifecycle == ElementLifecycle.Deleted)
        {
            _elements[element.Id] = new ElementState(ElementLifecycle.Modified, element);
        }
        else
        {
            _elements[element.Id] = existing with { Reference = element };
        }
    }

    /// <summary>Records an element modified during the call.</summary>
    /// <param name="element">Reference of the modified element.</param>
    public void RecordModified(ElementRef element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        MarkExplicit(element.Id);
        RecordModifiedCore(element);
    }

    private void RecordModifiedCore(ElementRef element)
    {
        if (!_elements.TryGetValue(element.Id, out ElementState existing))
        {
            _elements[element.Id] = new ElementState(ElementLifecycle.Modified, element);
        }
        else if (existing.Lifecycle == ElementLifecycle.Created)
        {
            // Created then modified in the same call stays Created.
            _elements[element.Id] = existing with { Reference = element };
        }
        else
        {
            _elements[element.Id] = new ElementState(ElementLifecycle.Modified, element);
        }
    }

    /// <summary>Records an element deleted during the call.</summary>
    /// <param name="elementId">64-bit id of the deleted element.</param>
    public void RecordDeleted(long elementId)
    {
        if (_elements.TryGetValue(elementId, out ElementState existing) && existing.Lifecycle == ElementLifecycle.Created)
        {
            // Created then deleted within the same call: net no-op.
            _ = _elements.Remove(elementId);
            RemoveChangesForElement(elementId);
            return;
        }

        _elements[elementId] = new ElementState(ElementLifecycle.Deleted, null);
    }

    /// <summary>Applies one batch of Revit <c>DocumentChanged</c> additions, modifications and deletions.</summary>
    /// <param name="added">Elements added in the committed transaction.</param>
    /// <param name="modified">Elements modified in the committed transaction.</param>
    /// <param name="deleted">64-bit ids of elements deleted in the committed transaction.</param>
    public void ApplyDocumentChanges(
        IEnumerable<ElementRef> added,
        IEnumerable<ElementRef> modified,
        IEnumerable<long> deleted)
    {
        if (added is null)
        {
            throw new ArgumentNullException(nameof(added));
        }

        if (modified is null)
        {
            throw new ArgumentNullException(nameof(modified));
        }

        if (deleted is null)
        {
            throw new ArgumentNullException(nameof(deleted));
        }

        foreach (ElementRef element in added)
        {
            RecordCreatedCore(element);
        }

        foreach (ElementRef element in modified)
        {
            RecordModifiedCore(element);
        }

        foreach (long id in deleted)
        {
            RecordDeleted(id);
        }
    }

    /// <summary>
    /// Applies one batch of Revit <c>DocumentChanged</c> additions, modifications and deletions, keeping the internal elements
    /// (<see cref="InternalElementRules"/>) out of what is shown and counted. An internal element is dropped from the modified
    /// and deleted lists and held apart when created; one that a handler recorded on purpose is a normal element.
    /// </summary>
    /// <param name="added">Elements added in the committed transaction.</param>
    /// <param name="modified">Elements modified in the committed transaction.</param>
    /// <param name="deleted">64-bit ids of elements deleted in the committed transaction.</param>
    /// <param name="internalIds">Ids among <paramref name="added"/> and <paramref name="modified"/> that are internal data.</param>
    public void ApplyDocumentChanges(
        IEnumerable<ElementRef> added,
        IEnumerable<ElementRef> modified,
        IEnumerable<long> deleted,
        ISet<long> internalIds)
    {
        if (added is null)
        {
            throw new ArgumentNullException(nameof(added));
        }

        if (modified is null)
        {
            throw new ArgumentNullException(nameof(modified));
        }

        if (deleted is null)
        {
            throw new ArgumentNullException(nameof(deleted));
        }

        if (internalIds is null)
        {
            throw new ArgumentNullException(nameof(internalIds));
        }

        foreach (ElementRef element in added)
        {
            if (internalIds.Contains(element.Id) && !_explicit.Contains(element.Id))
            {
                _ = _internalIds.Add(element.Id);
                _internalCreated[element.Id] = element;
            }
            else
            {
                RecordCreatedCore(element);
            }
        }

        foreach (ElementRef element in modified)
        {
            if (internalIds.Contains(element.Id) && !_explicit.Contains(element.Id))
            {
                _ = _internalIds.Add(element.Id);
            }
            else
            {
                RecordModifiedCore(element);
            }
        }

        foreach (long id in deleted)
        {
            // A deleted element can no longer be read: it is internal when this call already saw it as internal.
            if (_internalIds.Contains(id))
            {
                _ = _internalCreated.Remove(id);
                continue;
            }

            RecordDeleted(id);
        }
    }

    private void MarkExplicit(long id)
    {
        _ = _explicit.Add(id);
        if (_internalIds.Remove(id))
        {
            // A handler named it after the change feed saw it: it is a normal element.
            if (_internalCreated.TryGetValue(id, out ElementRef? created))
            {
                _ = _internalCreated.Remove(id);
                RecordCreatedCore(created);
            }
        }
    }

    /// <summary>
    /// Records one before/after value change on an element. Repeated changes on the same <c>(elementId, field)</c>
    /// merge into a single entry keeping the initial <paramref name="before"/> and the latest <paramref name="after"/>;
    /// a net no-op (<c>before == after</c>) is dropped.
    /// </summary>
    /// <param name="elementId">64-bit id of the element.</param>
    /// <param name="field">Technical field or parameter identifier.</param>
    /// <param name="before">Value before the change; null when newly created or unset.</param>
    /// <param name="after">Value after the change; null when cleared or deleted.</param>
    public void RecordChange(long elementId, string field, ParameterData? before, ParameterData? after)
    {
        if (string.IsNullOrWhiteSpace(field))
        {
            throw new ArgumentException("Field name must not be empty.", nameof(field));
        }

        var key = new ChangeKey(elementId, field);
        if (_changes.TryGetValue(key, out ChangeEntry existing))
        {
            if (Equals(existing.Before, after))
            {
                _ = _changes.Remove(key);
            }
            else
            {
                _changes[key] = existing with { After = after };
            }

            return;
        }

        if (!Equals(before, after))
        {
            _changes[key] = new ChangeEntry(before, after);
        }
    }

    /// <summary>Builds the ordered, capped snapshot of all recorded changes.</summary>
    /// <returns>The snapshot.</returns>
    public WriteChangeSnapshot Snapshot()
    {
        var created = new List<ElementRef>();
        var modified = new List<ElementRef>();
        var deleted = new List<DeletedElement>();

        foreach (KeyValuePair<long, ElementState> pair in _elements)
        {
            switch (pair.Value.Lifecycle)
            {
                case ElementLifecycle.Created when pair.Value.Reference is { } createdRef:
                    created.Add(createdRef);
                    break;
                case ElementLifecycle.Modified when pair.Value.Reference is { } modifiedRef:
                    modified.Add(modifiedRef);
                    break;
                case ElementLifecycle.Deleted:
                    deleted.Add(new DeletedElement(pair.Key));
                    break;
            }
        }

        created.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        modified.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        deleted.Sort(static (a, b) => a.Id.CompareTo(b.Id));

        List<ValueChange> orderedChanges = _changes
            .OrderBy(static pair => pair.Key.ElementId)
            .ThenBy(static pair => pair.Key.Field, StringComparer.Ordinal)
            .Select(static pair => new ValueChange(pair.Key.ElementId, pair.Key.Field, pair.Value.Before, pair.Value.After))
            .ToList();

        int totalChanges = orderedChanges.Count;
        IReadOnlyList<ValueChange> cappedChanges = totalChanges > _maxChanges
            ? orderedChanges.GetRange(0, _maxChanges)
            : orderedChanges;

        var internalCreated = new List<ElementRef>(_internalCreated.Values);
        internalCreated.Sort(static (a, b) => a.Id.CompareTo(b.Id));

        return new WriteChangeSnapshot(created, modified, deleted, cappedChanges, totalChanges, internalCreated);
    }

    private void RemoveChangesForElement(long elementId)
    {
        List<ChangeKey> toRemove = _changes.Keys.Where(key => key.ElementId == elementId).ToList();
        foreach (ChangeKey key in toRemove)
        {
            _ = _changes.Remove(key);
        }
    }

    private enum ElementLifecycle
    {
        Created,
        Modified,
        Deleted,
    }

    private readonly record struct ElementState(ElementLifecycle Lifecycle, ElementRef? Reference);

    private readonly record struct ChangeKey(long ElementId, string Field) : IEquatable<ChangeKey>
    {
        public bool Equals(ChangeKey other) =>
            ElementId == other.ElementId && string.Equals(Field, other.Field, StringComparison.Ordinal);

        public override int GetHashCode()
        {
            unchecked
            {
                return (ElementId.GetHashCode() * 397) ^ StringComparer.Ordinal.GetHashCode(Field);
            }
        }
    }

    private readonly record struct ChangeEntry(ParameterData? Before, ParameterData? After);
}
