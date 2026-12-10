// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.ApplicationServices;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;

namespace BIMproxy.Revit.Tools;

/// <summary>
/// Feeds and empties the pending set of the AI's writes (ADR 0032, section 1): a committed write enters it; the closing of the
/// document, a synchronization with central, an undo of that write by call id and a Ctrl+Z of the user take it out.
/// </summary>
public sealed class PendingChangesRecorder : IDisposable
{
    private readonly PendingChanges _pending;
    private readonly ModelVersionTracker _versions;
    private readonly IUndoStore _undoStore;
    private readonly ControlledApplication? _application;

    /// <summary>Initializes a new instance and subscribes to Revit events (Revit API context) when an application is given.</summary>
    /// <param name="pending">The pending set.</param>
    /// <param name="versions">Document change tracker (open generation).</param>
    /// <param name="undoStore">Undo record store.</param>
    /// <param name="application">Revit application whose events empty the set; null in tests.</param>
    public PendingChangesRecorder(
        PendingChanges pending,
        ModelVersionTracker versions,
        IUndoStore undoStore,
        ControlledApplication? application = null)
    {
        _pending = pending ?? throw new ArgumentNullException(nameof(pending));
        _versions = versions ?? throw new ArgumentNullException(nameof(versions));
        _undoStore = undoStore ?? throw new ArgumentNullException(nameof(undoStore));
        _application = application;
        _undoStore.Undone += OnUndone;
        if (_application is not null)
        {
            _application.DocumentClosing += OnDocumentClosing;
            _application.DocumentSynchronizedWithCentral += OnDocumentSynchronized;
            _application.DocumentChanged += OnDocumentChanged;
        }
    }

    /// <summary>Gets the pending set this recorder feeds.</summary>
    public PendingChanges Set => _pending;

    /// <summary>Called once after a write committed and its undo record was saved: adds it to the set when it changed the model.</summary>
    /// <param name="document">Target document.</param>
    /// <param name="callId">Call id of the write.</param>
    /// <param name="tool">Tool name.</param>
    /// <param name="snapshot">What the write changed.</param>
    public void OnWriteCommitted(ResolvedDocument document, string callId, string tool, WriteChangeSnapshot snapshot)
    {
        if (string.Equals(tool, UndoActionTool.Name, StringComparison.Ordinal) || snapshot.Created.Count + snapshot.Modified.Count + snapshot.Deleted.Count == 0)
        {
            return;
        }

        var ids = new List<string>(snapshot.Created.Count + snapshot.Modified.Count);
        foreach (ElementRef element in snapshot.Created)
        {
            ids.Add(element.UniqueId);
        }

        foreach (ElementRef element in snapshot.Modified)
        {
            ids.Add(element.UniqueId);
        }

        UndoRecord? record = _undoStore.TryGet(callId);
        _pending.Add(
            document.Id,
            _versions.GetOpenGeneration(document),
            new PendingEntry(
                callId,
                tool,
                record is not null,
                record is null ? snapshot.Deleted.Count > 0 : record.DeletedElementIds.Count > 0,
                ids));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _undoStore.Undone -= OnUndone;
        if (_application is not null)
        {
            _application.DocumentClosing -= OnDocumentClosing;
            _application.DocumentSynchronizedWithCentral -= OnDocumentSynchronized;
            _application.DocumentChanged -= OnDocumentChanged;
        }
    }

    private void OnUndone(object? sender, string callId) => _pending.Remove(callId);

    private void OnDocumentClosing(object? sender, Autodesk.Revit.DB.Events.DocumentClosingEventArgs e)
    {
        if (e.Document is { IsLinked: false } document)
        {
            _pending.Drop(DocumentResolver.GetId(document));
        }
    }

    private void OnDocumentSynchronized(object? sender, Autodesk.Revit.DB.Events.DocumentSynchronizedWithCentralEventArgs e)
    {
        if (e.Document is { IsLinked: false } document)
        {
            _pending.Keep(DocumentResolver.GetId(document));
        }
    }

    private void OnDocumentChanged(object? sender, Autodesk.Revit.DB.Events.DocumentChangedEventArgs e)
    {
        // Ctrl+Z of the user on a BIMproxy entry: Revit reports the operation and the names of what it undid.
        if (e.Operation != Autodesk.Revit.DB.Events.UndoOperation.TransactionUndone)
        {
            return;
        }

        foreach (string name in e.GetTransactionNames())
        {
            if (UndoEntryRules.IsUndoGroupName(name) || !name.StartsWith("BIMproxy: ", StringComparison.Ordinal))
            {
                continue;
            }

            int hash = name.LastIndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0)
            {
                _pending.Remove(name.Substring(hash + 2));
            }
        }
    }
}
