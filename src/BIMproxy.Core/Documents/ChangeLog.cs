// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Documents;

/// <summary>Kind of net change applied to an element across one or more transactions.</summary>
public enum ElementChangeKind
{
    /// <summary>The element was added after the baseline version.</summary>
    Added,

    /// <summary>The element existed at the baseline version and was modified.</summary>
    Modified,

    /// <summary>The element existed at the baseline version and was deleted.</summary>
    Deleted,
}

/// <summary>
/// Merged changes for a document strictly after <see cref="FromCounter"/> up to <see cref="ToCounter"/>.
/// Element id lists are sorted in ascending order and mutually disjoint.
/// </summary>
/// <param name="FromCounter">Baseline counter supplied by the caller.</param>
/// <param name="ToCounter">Latest counter covered by this snapshot.</param>
/// <param name="Added">Ids of elements added since <paramref name="FromCounter"/>, sorted ascending.</param>
/// <param name="Modified">Ids of elements modified since <paramref name="FromCounter"/>, sorted ascending.</param>
/// <param name="Deleted">Ids of elements deleted since <paramref name="FromCounter"/>, sorted ascending.</param>
/// <param name="TransactionNames">Transaction names recorded after <paramref name="FromCounter"/>, in chronological order.</param>
public sealed record MergedChanges(
    long FromCounter,
    long ToCounter,
    IReadOnlyList<long> Added,
    IReadOnlyList<long> Modified,
    IReadOnlyList<long> Deleted,
    IReadOnlyList<string> TransactionNames)
{
    /// <summary>Creates an empty change set for a baseline counter with no subsequent changes.</summary>
    /// <param name="counter">The counter.</param>
    /// <returns>An empty change set.</returns>
    public static MergedChanges Empty(long counter) =>
        new(counter, counter, Array.Empty<long>(), Array.Empty<long>(), Array.Empty<long>(), Array.Empty<string>());
}

/// <summary>
/// Bounded, thread-safe per-document history of Revit <c>DocumentChanged</c> transactions.
/// Stores up to <see cref="MaxElementEntries"/> element entries (sum of added, modified and deleted ids across kept
/// counters), evicting the oldest counters first and remembering the lowest counter still available.
/// </summary>
public sealed class ChangeLog
{
    /// <summary>Default maximum number of element entries kept per document.</summary>
    public const int DefaultMaxElementEntries = 100_000;

    private readonly object _gate = new();
    private readonly Queue<Entry> _entries = new();
    private readonly int _maxElementEntries;
    private long _currentCounter;
    private long _lowestAvailableCounter;
    private int _storedElementEntries;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="maxElementEntries">Maximum number of element entries retained before evicting oldest counters.</param>
    public ChangeLog(int maxElementEntries = DefaultMaxElementEntries)
    {
        if (maxElementEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxElementEntries), "Maximum element entries must be at least 1.");
        }

        _maxElementEntries = maxElementEntries;
    }

    /// <summary>Gets the maximum number of element entries retained.</summary>
    public int MaxElementEntries => _maxElementEntries;

    /// <summary>Gets the current counter of the document (0 before any recorded change).</summary>
    public long CurrentCounter
    {
        get
        {
            lock (_gate)
            {
                return _currentCounter;
            }
        }
    }

    /// <summary>Gets the lowest baseline counter for which all subsequent changes are still available.</summary>
    public long LowestAvailableCounter
    {
        get
        {
            lock (_gate)
            {
                return _lowestAvailableCounter;
            }
        }
    }

    /// <summary>Gets the number of element entries currently retained in memory.</summary>
    public int StoredElementEntries
    {
        get
        {
            lock (_gate)
            {
                return _storedElementEntries;
            }
        }
    }

    /// <summary>Records one committed, undone or redone transaction and returns the new counter.</summary>
    /// <param name="added">64-bit ids of added elements.</param>
    /// <param name="modified">64-bit ids of modified elements.</param>
    /// <param name="deleted">64-bit ids of deleted elements.</param>
    /// <param name="transactionNames">Transaction names associated with the event.</param>
    /// <returns>The incremented counter assigned to this change.</returns>
    public long Record(
        IEnumerable<long> added,
        IEnumerable<long> modified,
        IEnumerable<long> deleted,
        IEnumerable<string> transactionNames)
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

        if (transactionNames is null)
        {
            throw new ArgumentNullException(nameof(transactionNames));
        }

        long[] addedCopy = added.ToArray();
        long[] modifiedCopy = modified.ToArray();
        long[] deletedCopy = deleted.ToArray();
        string[] namesCopy = transactionNames.Where(static n => !string.IsNullOrEmpty(n)).ToArray();

        lock (_gate)
        {
            _currentCounter++;
            var entry = new Entry(_currentCounter, addedCopy, modifiedCopy, deletedCopy, namesCopy);
            _entries.Enqueue(entry);
            _storedElementEntries += entry.ElementCount;

            while (_storedElementEntries > _maxElementEntries && _entries.Count > 0)
            {
                Entry dropped = _entries.Dequeue();
                _storedElementEntries -= dropped.ElementCount;
                _lowestAvailableCounter = dropped.Counter;
            }

            return _currentCounter;
        }
    }

    /// <summary>
    /// Merges all changes strictly after <paramref name="sinceCounter"/> up to the current counter.
    /// Returns false when <paramref name="sinceCounter"/> is older than <see cref="LowestAvailableCounter"/>
    /// or greater than <see cref="CurrentCounter"/>.
    /// </summary>
    /// <param name="sinceCounter">Baseline counter from a previous model version token.</param>
    /// <param name="changes">The merged changes when available.</param>
    /// <returns>True when the complete change history since <paramref name="sinceCounter"/> is available.</returns>
    public bool TryGetChangesSince(long sinceCounter, out MergedChanges changes) =>
        TryGetChangesSince(sinceCounter, null, out changes);

    /// <summary>
    /// Same as <see cref="TryGetChangesSince(long, out MergedChanges)"/>, skipping the entries for which
    /// <paramref name="skipEntry"/> returns true (called with the transaction names of the entry).
    /// </summary>
    /// <param name="sinceCounter">Baseline counter from a previous model version token.</param>
    /// <param name="skipEntry">Optional filter on the transaction names of each entry.</param>
    /// <param name="changes">The merged changes when available.</param>
    /// <returns>True when the complete change history since <paramref name="sinceCounter"/> is available.</returns>
    public bool TryGetChangesSince(long sinceCounter, Func<IReadOnlyList<string>, bool>? skipEntry, out MergedChanges changes)
    {
        lock (_gate)
        {
            if (sinceCounter < _lowestAvailableCounter || sinceCounter > _currentCounter)
            {
                changes = default!;
                return false;
            }

            if (sinceCounter == _currentCounter)
            {
                changes = MergedChanges.Empty(sinceCounter);
                return true;
            }

            var states = new Dictionary<long, ElementChangeKind>();
            var transactionNames = new List<string>();

            foreach (Entry entry in _entries)
            {
                if (entry.Counter <= sinceCounter || (skipEntry is not null && skipEntry(entry.TransactionNames)))
                {
                    continue;
                }

                Apply(states, entry);
                transactionNames.AddRange(entry.TransactionNames);
            }

            var added = new List<long>();
            var modified = new List<long>();
            var deleted = new List<long>();

            foreach (KeyValuePair<long, ElementChangeKind> pair in states)
            {
                switch (pair.Value)
                {
                    case ElementChangeKind.Added:
                        added.Add(pair.Key);
                        break;
                    case ElementChangeKind.Modified:
                        modified.Add(pair.Key);
                        break;
                    case ElementChangeKind.Deleted:
                        deleted.Add(pair.Key);
                        break;
                }
            }

            added.Sort();
            modified.Sort();
            deleted.Sort();

            changes = new MergedChanges(sinceCounter, _currentCounter, added, modified, deleted, transactionNames);
            return true;
        }
    }

    /// <summary>Clears all recorded entries and resets counters.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _currentCounter = 0;
            _lowestAvailableCounter = 0;
            _storedElementEntries = 0;
        }
    }

    private static void Apply(Dictionary<long, ElementChangeKind> states, Entry entry)
    {
        foreach (long id in entry.Added)
        {
            if (!states.TryGetValue(id, out ElementChangeKind current))
            {
                states[id] = ElementChangeKind.Added;
            }
            else if (current == ElementChangeKind.Deleted)
            {
                // Deleted then re-added (for example via Undo): the element existed at baseline and now exists again.
                states[id] = ElementChangeKind.Modified;
            }
        }

        foreach (long id in entry.Modified)
        {
            if (!states.TryGetValue(id, out ElementChangeKind current))
            {
                states[id] = ElementChangeKind.Modified;
            }
            else if (current == ElementChangeKind.Deleted)
            {
                states[id] = ElementChangeKind.Modified;
            }

            // Added then modified stays Added; Modified then modified stays Modified.
        }

        foreach (long id in entry.Deleted)
        {
            if (states.TryGetValue(id, out ElementChangeKind current) && current == ElementChangeKind.Added)
            {
                // Added then deleted since baseline: net no-op, do not report.
                states.Remove(id);
            }
            else
            {
                // Untouched or modified then deleted -> Deleted.
                states[id] = ElementChangeKind.Deleted;
            }
        }
    }

    private sealed class Entry
    {
        public Entry(long counter, long[] added, long[] modified, long[] deleted, string[] transactionNames)
        {
            Counter = counter;
            Added = added;
            Modified = modified;
            Deleted = deleted;
            TransactionNames = transactionNames;
            ElementCount = added.Length + modified.Length + deleted.Length;
        }

        public long Counter { get; }

        public long[] Added { get; }

        public long[] Modified { get; }

        public long[] Deleted { get; }

        public string[] TransactionNames { get; }

        public int ElementCount { get; }
    }
}
