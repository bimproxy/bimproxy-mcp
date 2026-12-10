// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Writes;

/// <summary>Why the pending set of a document cannot be undone together.</summary>
public enum PendingBlockedReason
{
    /// <summary>Nothing blocks Undo all.</summary>
    None,

    /// <summary>An action of the set deleted elements on purpose: ADR 0008 does not restore deletions.</summary>
    ContainsDeletions,

    /// <summary>An action of the set has no undo record.</summary>
    NotUndoable,
}

/// <summary>One write of the AI that the user has not kept yet.</summary>
public sealed record PendingEntry(
    string CallId,
    string Tool,
    bool HasUndoRecord,
    bool HasDeletions,
    IReadOnlyList<string> UniqueIds);

/// <summary>What the user sees of the pending set of one document (ADR 0032, section 5).</summary>
public sealed record PendingChangesState(
    string DocumentId,
    int ActionCount,
    int ElementCount,
    IReadOnlyList<string> UniqueIds,
    bool CanUndoAll,
    PendingBlockedReason BlockedReason,
    string? BlockingCallId = null)
{
    /// <summary>Whether the set is empty.</summary>
    public bool IsEmpty => ActionCount == 0;
}

/// <summary>The part of the pending set that the user interface reads.</summary>
public interface IPendingChanges
{
    /// <summary>Raised after the set of a document changed (carries the document id); never while a lock is held.</summary>
    event EventHandler<string>? Changed;

    /// <summary>Returns the state of the set of <paramref name="documentId"/> (zero actions when empty).</summary>
    PendingChangesState GetState(string documentId);

    /// <summary>Empties the set of <paramref name="documentId"/>: the user keeps the changes.</summary>
    void Keep(string documentId);
}

/// <summary>
/// Writes of the AI that the user has not kept yet, per open document (ADR 0032).
/// Thread-safe: written from the Revit thread, read from the UI thread.
/// </summary>
public sealed class PendingChanges : IPendingChanges
{
    /// <summary>Largest number of unique ids carried by a <see cref="PendingChangesState"/>.</summary>
    public const int MaxHighlightedElements = 200;

    private readonly object _gate = new();
    private readonly Dictionary<string, DocumentSet> _sets = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public event EventHandler<string>? Changed;

    /// <summary>Adds one committed write that changed the model.</summary>
    public void Add(string documentId, string? openGeneration, PendingEntry entry)
    {
        if (string.IsNullOrEmpty(documentId))
        {
            throw new ArgumentException("A document id is required.", nameof(documentId));
        }

        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        lock (_gate)
        {
            if (!_sets.TryGetValue(documentId, out DocumentSet? set)
                || !string.Equals(set.Generation, openGeneration, StringComparison.Ordinal))
            {
                set = new DocumentSet(openGeneration);
                _sets[documentId] = set;
            }

            set.Entries.Add(entry);
        }

        Raise(documentId);
    }

    /// <summary>Returns the entries of the set of <paramref name="documentId"/>, oldest first.</summary>
    public IReadOnlyList<PendingEntry> GetEntries(string documentId)
    {
        lock (_gate)
        {
            return _sets.TryGetValue(documentId, out DocumentSet? set) ? set.Entries.ToArray() : Array.Empty<PendingEntry>();
        }
    }

    /// <inheritdoc />
    public PendingChangesState GetState(string documentId)
    {
        PendingEntry[] entries;
        lock (_gate)
        {
            entries = _sets.TryGetValue(documentId, out DocumentSet? set) ? set.Entries.ToArray() : [];
        }

        return Summarize(documentId, entries);
    }

    /// <inheritdoc />
    public void Keep(string documentId) => Drop(documentId);

    /// <summary>Takes one action out of the set (it was undone by its call id or by the user).</summary>
    public void Remove(string callId)
    {
        string? changed = null;
        lock (_gate)
        {
            foreach (KeyValuePair<string, DocumentSet> pair in _sets)
            {
                int index = pair.Value.Entries.FindIndex(e => string.Equals(e.CallId, callId, StringComparison.Ordinal));
                if (index < 0)
                {
                    continue;
                }

                pair.Value.Entries.RemoveAt(index);
                changed = pair.Key;
                if (pair.Value.Entries.Count == 0)
                {
                    _ = _sets.Remove(pair.Key);
                }

                break;
            }
        }

        if (changed is not null)
        {
            Raise(changed);
        }
    }

    /// <summary>Forgets the set of <paramref name="documentId"/>.</summary>
    public void Drop(string documentId)
    {
        bool had;
        lock (_gate)
        {
            had = _sets.Remove(documentId);
        }

        if (had)
        {
            Raise(documentId);
        }
    }

    private static PendingChangesState Summarize(string documentId, PendingEntry[] entries)
    {
        if (entries.Length == 0)
        {
            return new PendingChangesState(documentId, 0, 0, [], CanUndoAll: false, PendingBlockedReason.None);
        }

        var elements = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        PendingBlockedReason reason = PendingBlockedReason.None;
        string? blocking = null;
        foreach (PendingEntry entry in entries)
        {
            foreach (string id in entry.UniqueIds)
            {
                if (elements.Add(id) && ordered.Count < MaxHighlightedElements)
                {
                    ordered.Add(id);
                }
            }

            if (reason == PendingBlockedReason.None && (entry.HasDeletions || !entry.HasUndoRecord))
            {
                reason = entry.HasDeletions ? PendingBlockedReason.ContainsDeletions : PendingBlockedReason.NotUndoable;
                blocking = entry.CallId;
            }
        }

        return new PendingChangesState(
            documentId,
            entries.Length,
            elements.Count,
            ordered,
            CanUndoAll: reason == PendingBlockedReason.None,
            reason,
            blocking);
    }

    private void Raise(string documentId) => Changed?.Invoke(this, documentId);

    private sealed class DocumentSet
    {
        public DocumentSet(string? generation) => Generation = generation;

        public string? Generation { get; }

        public List<PendingEntry> Entries { get; } = [];
    }
}
