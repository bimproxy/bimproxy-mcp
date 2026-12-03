// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using BIMproxy.Core.Documents;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// Tracks committed, undone and redone transactions per document (<c>DocumentChanged</c>), whoever made them,
/// maintains a bounded <see cref="ChangeLog"/> per open document, clears it on <c>DocumentClosing</c>,
/// and issues the model version token of every response. The epoch of a token holds the host session epoch and the open
/// generation of the document (a new one at each <c>DocumentOpened</c>), so a token or an undo record of a previous open of the
/// same document is stale even though the document id and the counter start again.
/// </summary>
public sealed class ModelVersionTracker : IDisposable
{
    private readonly ConcurrentDictionary<string, ChangeLog> _logs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WriteTrackingScope> _activeScopes = new(StringComparer.Ordinal);
    private readonly ControlledApplication _application;
    private readonly string _epoch;
    private readonly Core.Writes.OpenGenerationRegistry _generations = new();

    /// <summary>Initializes a new instance and subscribes to Revit events. Revit API context only.</summary>
    /// <param name="application">Revit controlled application.</param>
    /// <param name="epoch">Host session epoch, unique per Revit session.</param>
    public ModelVersionTracker(ControlledApplication application, string epoch)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _epoch = epoch ?? throw new ArgumentNullException(nameof(epoch));
        _application.DocumentChanged += OnDocumentChanged;
        _application.DocumentClosing += OnDocumentClosing;
        _application.DocumentOpened += OnDocumentOpened;
    }

    /// <summary>
    /// Starts a write tracking scope for one BIMproxy <c>TransactionGroup</c> on <paramref name="documentId"/>.
    /// Intermediate committed transactions inside the group are forwarded to <paramref name="onCommitted"/> and buffered;
    /// calling <see cref="WriteTrackingScope.Commit"/> flushes one merged entry under the assimilated group name,
    /// while disposing without committing (dry run, rollback, exception) leaves the model version unchanged.
    /// </summary>
    /// <param name="documentId">Document id.</param>
    /// <param name="onCommitted">Optional callback invoked synchronously on each committed inner transaction.</param>
    /// <returns>The active scope.</returns>
    public WriteTrackingScope BeginWriteScope(
        string documentId,
        Action<IReadOnlyList<long>, IReadOnlyList<long>, IReadOnlyList<long>>? onCommitted = null)
    {
        if (string.IsNullOrEmpty(documentId))
        {
            throw new ArgumentException("Document id must not be empty.", nameof(documentId));
        }

        var scope = new WriteTrackingScope(this, documentId, onCommitted);
        if (!_activeScopes.TryAdd(documentId, scope))
        {
            throw new InvalidOperationException("A write tracking scope is already active for document '" + documentId + "'.");
        }

        return scope;
    }

    /// <summary>Returns the current token of a document.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The token.</returns>
    public ModelVersionToken GetToken(ResolvedDocument document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        long counter = _logs.TryGetValue(document.Id, out ChangeLog? log) ? log.CurrentCounter : 0;
        return new ModelVersionToken(document.Id, EpochOf(document.Id), counter);
    }

    /// <summary>Returns the open generation of a document: it changes each time the document is opened.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The generation.</returns>
    public string GetOpenGeneration(ResolvedDocument document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return _generations.Get(document.Id);
    }

    private string EpochOf(string documentId) => _epoch + "-" + _generations.Get(documentId);

    /// <summary>
    /// Returns the merged changes for <paramref name="document"/> since <paramref name="sinceToken"/>.
    /// Returns false when the token belongs to another Revit session epoch or its counter is no longer available.
    /// </summary>
    /// <param name="document">The target document (must match <paramref name="sinceToken"/>.<see cref="ModelVersionToken.DocumentId"/>).</param>
    /// <param name="sinceToken">Baseline token supplied by the AI.</param>
    /// <param name="changes">The merged changes when available.</param>
    /// <param name="currentToken">The current token of the document.</param>
    /// <returns>True when the full change history since <paramref name="sinceToken"/> is available.</returns>
    public bool TryGetChangesSince(
        ResolvedDocument document,
        ModelVersionToken sinceToken,
        out MergedChanges changes,
        out ModelVersionToken currentToken) =>
        TryGetChangesSince(document, sinceToken, null, out changes, out currentToken);

    /// <summary>Same as the other overload, skipping change entries whose transaction names match <paramref name="skipEntry"/>.</summary>
    /// <param name="document">Document.</param>
    /// <param name="sinceToken">Baseline token.</param>
    /// <param name="skipEntry">Optional filter on the transaction names of each entry.</param>
    /// <param name="changes">Merged changes.</param>
    /// <param name="currentToken">Current token.</param>
    /// <returns>True when the history is available.</returns>
    public bool TryGetChangesSince(
        ResolvedDocument document,
        ModelVersionToken sinceToken,
        Func<IReadOnlyList<string>, bool>? skipEntry,
        out MergedChanges changes,
        out ModelVersionToken currentToken)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        string epoch = EpochOf(document.Id);
        if (!string.Equals(sinceToken.Epoch, epoch, StringComparison.Ordinal))
        {
            changes = default!;
            currentToken = GetToken(document);
            return false;
        }

        if (_logs.TryGetValue(document.Id, out ChangeLog? log))
        {
            bool available = log.TryGetChangesSince(sinceToken.Counter, skipEntry, out changes);
            long counter = available ? changes.ToCounter : log.CurrentCounter;
            currentToken = new ModelVersionToken(document.Id, epoch, counter);
            return available;
        }

        currentToken = new ModelVersionToken(document.Id, epoch, 0);
        if (sinceToken.Counter == 0)
        {
            changes = MergedChanges.Empty(0);
            return true;
        }

        changes = default!;
        return false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _application.DocumentChanged -= OnDocumentChanged;
        _application.DocumentClosing -= OnDocumentClosing;
        _application.DocumentOpened -= OnDocumentOpened;
    }

    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        Document? document = e.GetDocument();
        if (document is null || document.IsLinked)
        {
            return;
        }

        string id = DocumentResolver.GetId(document);
        long[] added = ToInt64Ids(e.GetAddedElementIds());
        long[] modified = ToInt64Ids(e.GetModifiedElementIds());
        long[] deleted = ToInt64Ids(e.GetDeletedElementIds());

        if (_activeScopes.TryGetValue(id, out WriteTrackingScope? scope))
        {
            if (e.Operation == UndoOperation.TransactionCommitted)
            {
                scope.Buffer(added, modified, deleted);
            }

            return;
        }

        ChangeLog log = _logs.GetOrAdd(id, static _ => new ChangeLog());
        log.Record(added, modified, deleted, e.GetTransactionNames());
    }

    internal void CommitScope(WriteTrackingScope scope, string transactionGroupName)
    {
        if (scope.HasBufferedChanges)
        {
            ChangeLog log = _logs.GetOrAdd(scope.DocumentId, static _ => new ChangeLog());
            (long[] added, long[] modified, long[] deleted) = scope.MergeBuffered();
            _ = log.Record(added, modified, deleted, [transactionGroupName]);
        }

        _ = _activeScopes.TryRemove(scope.DocumentId, out _);
    }

    internal void ReleaseScope(WriteTrackingScope scope)
    {
        _ = _activeScopes.TryRemove(scope.DocumentId, out _);
    }

    private void OnDocumentOpened(object? sender, DocumentOpenedEventArgs e)
    {
        Document? document = e.Document;
        if (document is null || document.IsLinked)
        {
            return;
        }

        _ = _generations.Open(DocumentResolver.GetId(document));
    }

    private void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        Document? document = e.Document;
        if (document is null || document.IsLinked)
        {
            return;
        }

        string id = DocumentResolver.GetId(document);
        _generations.Close(id);
        if (_logs.TryRemove(id, out ChangeLog? log))
        {
            log.Clear();
        }
    }

    private static long[] ToInt64Ids(ICollection<ElementId> ids)
    {
        if (ids.Count == 0)
        {
            return Array.Empty<long>();
        }

        var result = new long[ids.Count];
        int index = 0;
        foreach (ElementId id in ids)
        {
            result[index++] = RevitElements.ToInt64(id);
        }

        return result;
    }
}

/// <summary>
/// Buffers <c>DocumentChanged</c> events for one BIMproxy write <c>TransactionGroup</c> so rolled-back dry runs and
/// aborted writes leave <see cref="ModelVersionTracker"/> unchanged, while assimilated writes produce one entry.
/// </summary>
public sealed class WriteTrackingScope : IDisposable
{
    private readonly ModelVersionTracker _owner;
    private readonly Action<IReadOnlyList<long>, IReadOnlyList<long>, IReadOnlyList<long>>? _onCommitted;
    private readonly Dictionary<long, ElementChangeKind> _states = new();
    private bool _closed;

    internal WriteTrackingScope(
        ModelVersionTracker owner,
        string documentId,
        Action<IReadOnlyList<long>, IReadOnlyList<long>, IReadOnlyList<long>>? onCommitted)
    {
        _owner = owner;
        DocumentId = documentId;
        _onCommitted = onCommitted;
    }

    internal string DocumentId { get; }

    internal bool HasBufferedChanges { get; private set; }

    internal void Buffer(long[] added, long[] modified, long[] deleted)
    {
        HasBufferedChanges = true;
        foreach (long id in added)
        {
            if (!_states.TryGetValue(id, out ElementChangeKind current))
            {
                _states[id] = ElementChangeKind.Added;
            }
            else if (current == ElementChangeKind.Deleted)
            {
                _states[id] = ElementChangeKind.Modified;
            }
        }

        foreach (long id in modified)
        {
            if (!_states.TryGetValue(id, out ElementChangeKind current) || current == ElementChangeKind.Deleted)
            {
                _states[id] = ElementChangeKind.Modified;
            }
        }

        foreach (long id in deleted)
        {
            if (_states.TryGetValue(id, out ElementChangeKind current) && current == ElementChangeKind.Added)
            {
                _ = _states.Remove(id);
            }
            else
            {
                _states[id] = ElementChangeKind.Deleted;
            }
        }

        _onCommitted?.Invoke(added, modified, deleted);
    }

    internal (long[] Added, long[] Modified, long[] Deleted) MergeBuffered()
    {
        var added = new List<long>();
        var modified = new List<long>();
        var deleted = new List<long>();
        foreach (KeyValuePair<long, ElementChangeKind> pair in _states)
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
        return (added.ToArray(), modified.ToArray(), deleted.ToArray());
    }

    /// <summary>Flushes all buffered changes as one assimilated entry and closes the scope.</summary>
    /// <param name="transactionGroupName">Assimilated transaction group name.</param>
    public void Commit(string transactionGroupName)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _owner.CommitScope(this, transactionGroupName);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _owner.ReleaseScope(this);
    }
}
