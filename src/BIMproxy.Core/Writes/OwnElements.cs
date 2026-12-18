// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Writes;

/// <summary>
/// The elements that committed writes of one MCP session created, per document (ADR 0037 section 2). Memory only: they do
/// not count in the confirmation thresholds, because an agent that deletes or edits its own work does not touch the user's.
/// </summary>
/// <remarks>
/// An element is own only when both its id and its unique id match what was recorded at creation. A document that was
/// closed and opened again has a new generation and starts empty. The set is capped; past the cap, new elements are not
/// recorded and count as the user's (the safe side).
/// </remarks>
public sealed class OwnElements
{
    /// <summary>Largest number of own elements kept for one session and document.</summary>
    public const int MaxPerDocument = 100_000;

    private readonly object _gate = new();
    private readonly Dictionary<(string Session, string Document), Entry> _entries = [];

    /// <summary>Records the elements a committed write of the session created.</summary>
    public void Add(string? sessionId, string documentId, string generation, IEnumerable<(long Id, string UniqueId)> created)
    {
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(documentId) || created is null)
        {
            return;
        }

        lock (_gate)
        {
            Entry entry = GetEntry(sessionId!, documentId, generation, create: true)!;
            foreach ((long id, string uniqueId) in created)
            {
                if (string.IsNullOrEmpty(uniqueId))
                {
                    continue;
                }

                if (entry.Elements.Count >= MaxPerDocument && !entry.Elements.ContainsKey(id))
                {
                    break;
                }

                entry.Elements[id] = uniqueId;
            }
        }
    }

    /// <summary>Tells how many of the elements the session created in this open of the document.</summary>
    public int Count(string? sessionId, string documentId, string generation, IEnumerable<(long Id, string UniqueId)> elements)
    {
        if (string.IsNullOrEmpty(sessionId) || elements is null)
        {
            return 0;
        }

        lock (_gate)
        {
            Entry? entry = GetEntry(sessionId!, documentId, generation, create: false);
            if (entry is null || entry.Elements.Count == 0)
            {
                return 0;
            }

            var seen = new HashSet<long>();
            foreach ((long id, string uniqueId) in elements)
            {
                if (entry.Elements.TryGetValue(id, out string? recorded)
                    && string.Equals(recorded, uniqueId, StringComparison.Ordinal))
                {
                    _ = seen.Add(id);
                }
            }

            return seen.Count;
        }
    }

    /// <summary>Tells whether the session has recorded any element of this open of the document.</summary>
    public bool Any(string? sessionId, string documentId, string generation)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        lock (_gate)
        {
            Entry? entry = GetEntry(sessionId!, documentId, generation, create: false);
            return entry is not null && entry.Elements.Count > 0;
        }
    }

    /// <summary>Forgets elements that no longer exist (deleted, or removed by an undo), for every session.</summary>
    public void Forget(string documentId, IEnumerable<long> ids)
    {
        if (ids is null)
        {
            return;
        }

        List<long> list = [.. ids];
        lock (_gate)
        {
            foreach (KeyValuePair<(string Session, string Document), Entry> pair in _entries)
            {
                if (!string.Equals(pair.Key.Document, documentId, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (long id in list)
                {
                    _ = pair.Value.Elements.Remove(id);
                }
            }
        }
    }

    /// <summary>Forgets everything a session created (the session ended).</summary>
    public void ForgetSession(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        lock (_gate)
        {
            foreach ((string Session, string Document) key in new List<(string Session, string Document)>(_entries.Keys))
            {
                if (string.Equals(key.Session, sessionId, StringComparison.Ordinal))
                {
                    _ = _entries.Remove(key);
                }
            }
        }
    }

    /// <summary>Forgets everything of a document (development and test hook).</summary>
    public void ForgetDocument(string documentId)
    {
        lock (_gate)
        {
            foreach ((string Session, string Document) key in new List<(string Session, string Document)>(_entries.Keys))
            {
                if (string.Equals(key.Document, documentId, StringComparison.Ordinal))
                {
                    _ = _entries.Remove(key);
                }
            }
        }
    }

    private Entry? GetEntry(string sessionId, string documentId, string generation, bool create)
    {
        var key = (sessionId, documentId);
        if (_entries.TryGetValue(key, out Entry? entry))
        {
            if (string.Equals(entry.Generation, generation, StringComparison.Ordinal))
            {
                return entry;
            }

            // The document was closed and opened again: what was recorded belongs to the previous open.
            _ = _entries.Remove(key);
        }

        if (!create)
        {
            return null;
        }

        entry = new Entry(generation);
        _entries[key] = entry;
        return entry;
    }

    private sealed class Entry
    {
        public Entry(string generation)
        {
            Generation = generation;
        }

        public string Generation { get; }

        public Dictionary<long, string> Elements { get; } = [];
    }
}

/// <summary>The own elements of one call: a session, a document and the open of that document it runs on.</summary>
public sealed class OwnElementView
{
    private readonly OwnElements _own;
    private readonly string _sessionId;
    private readonly string _documentId;
    private readonly string _generation;

    /// <summary>Initializes a new instance.</summary>
    public OwnElementView(OwnElements own, string sessionId, string documentId, string generation)
    {
        _own = own ?? throw new ArgumentNullException(nameof(own));
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _documentId = documentId ?? throw new ArgumentNullException(nameof(documentId));
        _generation = generation ?? throw new ArgumentNullException(nameof(generation));
    }

    /// <summary>Gets a value indicating whether the session recorded any element in this document.</summary>
    public bool HasAny => _own.Any(_sessionId, _documentId, _generation);

    /// <summary>Tells how many of the elements the session created.</summary>
    public int Count(IEnumerable<(long Id, string UniqueId)> elements) => _own.Count(_sessionId, _documentId, _generation, elements);

    /// <summary>Records elements the call created.</summary>
    public void Add(IEnumerable<(long Id, string UniqueId)> created) => _own.Add(_sessionId, _documentId, _generation, created);
}
