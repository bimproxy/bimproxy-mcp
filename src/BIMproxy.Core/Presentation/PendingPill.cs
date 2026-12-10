// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Presentation;

/// <summary>What the pill needs to know of the pending changes of one document (a view of ADR 0032 section 5).</summary>
/// <param name="DocumentId">Document the set belongs to.</param>
/// <param name="ElementCount">Number of distinct elements the AI changed and the user has not kept.</param>
/// <param name="UniqueIds">Unique ids of these elements, at most 200 (for the highlight).</param>
/// <param name="CanUndoAll">False when the set cannot be undone together (a deletion, a missing undo record).</param>
public sealed record PendingSnapshot(
    string DocumentId,
    int ElementCount,
    IReadOnlyList<string> UniqueIds,
    bool CanUndoAll);

/// <summary>
/// The narrow seam between the pill and the pending-changes engine. The add-in implements it over <c>IPendingChanges</c>
/// and <c>IUndoActionRunner.UndoPendingAsync</c> (ADR 0032); tests implement it with a fake.
/// </summary>
public interface IPendingPillSource
{
    /// <summary>Raised, from any thread, with the id of the document whose set changed.</summary>
    event EventHandler<string>? Changed;

    /// <summary>Gets the set of a document, or null when nothing is pending.</summary>
    /// <param name="documentId">Document id.</param>
    /// <returns>The set, or null.</returns>
    PendingSnapshot? GetPending(string documentId);

    /// <summary>Keeps the changes of a document: the set is emptied, nothing else happens.</summary>
    /// <param name="documentId">Document id.</param>
    void Keep(string documentId);

    /// <summary>Undoes the whole set of a document in one step.</summary>
    /// <param name="documentId">Document id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The outcome; a failed outcome means nothing was undone.</returns>
    Task<UndoUiOutcome> UndoAllAsync(string documentId, CancellationToken cancellationToken);
}

/// <summary>
/// Ties the pending set of the active document to the <see cref="OverlayScheduler"/>: follows the changes of the set,
/// the active document, Keep and Undo all. Used on the Revit main thread only; no Revit API here.
/// </summary>
public sealed class PendingPillCoordinator
{
    private readonly IPendingPillSource _source;
    private readonly OverlayScheduler _scheduler;
    private string? _activeDocumentId;
    private bool _undoing;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="source">The pending-changes engine.</param>
    /// <param name="scheduler">The scheduler to feed.</param>
    public PendingPillCoordinator(IPendingPillSource source, OverlayScheduler scheduler)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
    }

    /// <summary>Gets the id of the active document, or null when none is open.</summary>
    public string? ActiveDocumentId => _activeDocumentId;

    /// <summary>Gets the set of the active document, or null.</summary>
    public PendingSnapshot? Current => _activeDocumentId is null ? null : _source.GetPending(_activeDocumentId);

    /// <summary>Tells that the user activated a document (or none). The pill shows that document's set.</summary>
    /// <param name="documentId">Id of the active document, or null.</param>
    /// <returns>True when the active document changed.</returns>
    public bool SetActiveDocument(string? documentId)
    {
        if (string.Equals(_activeDocumentId, documentId, StringComparison.Ordinal))
        {
            return false;
        }

        _activeDocumentId = documentId;
        Refresh();
        return true;
    }

    /// <summary>Tells that the set of a document changed. Only the active document's set is shown.</summary>
    /// <param name="documentId">Document whose set changed.</param>
    /// <returns>True when the change concerns the active document.</returns>
    public bool OnChanged(string documentId)
    {
        if (!string.Equals(_activeDocumentId, documentId, StringComparison.Ordinal))
        {
            return false;
        }

        Refresh();
        return true;
    }

    /// <summary>Keep: the changes stay in the model and the set is emptied.</summary>
    public void Keep()
    {
        if (_activeDocumentId is { } id && !_undoing)
        {
            _source.Keep(id);
            Refresh();
        }
    }

    /// <summary>Undo all: Working with no button while it runs, then nothing on success or the refusal sentence.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that ends when the undo ended.</returns>
    public async Task UndoAllAsync(CancellationToken cancellationToken)
    {
        if (_activeDocumentId is not { } id || _undoing)
        {
            return;
        }

        _undoing = true;
        _scheduler.BeginUndoAll();
        UndoUiOutcome outcome;
        try
        {
            outcome = await _source.UndoAllAsync(id, cancellationToken).ConfigureAwait(true);
        }
#pragma warning disable CA1031 // UI boundary: any failure of the undo is said as a refusal, the technical text stays in the log.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            outcome = new UndoUiOutcome(false, "internal_error", ex.Message);
        }

        _undoing = false;
        Refresh();
        bool stillPending = _source.GetPending(id) is { ElementCount: > 0 };
        _scheduler.EndUndoAll(refused: !outcome.Succeeded && stillPending);
    }

    private void Refresh() => _scheduler.SetPending(Current);
}
