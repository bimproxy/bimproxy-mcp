// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.Tools;

/// <summary>The pill's view of the pending-changes engine (ADR 0032): forwards the change event.</summary>
internal sealed class PendingPillSource : IPendingPillSource
{
    private readonly IPendingChanges _pending;
    private readonly IUndoActionRunner _runner;

    /// <summary>Initializes a new instance.</summary>
    public PendingPillSource(IPendingChanges pending, IUndoActionRunner runner)
    {
        _pending = pending ?? throw new ArgumentNullException(nameof(pending));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    /// <inheritdoc />
    public event EventHandler<string>? Changed
    {
        add => _pending.Changed += value;
        remove => _pending.Changed -= value;
    }

    /// <inheritdoc />
    public PendingSnapshot? GetPending(string documentId)
    {
        PendingChangesState state = _pending.GetState(documentId);
        return state.ActionCount == 0
            ? null
            : new PendingSnapshot(state.DocumentId, state.ElementCount, state.UniqueIds, state.CanUndoAll);
    }

    /// <inheritdoc />
    public void Keep(string documentId) => _pending.Keep(documentId);

    /// <inheritdoc />
    public Task<UndoUiOutcome> UndoAllAsync(string documentId, CancellationToken cancellationToken) =>
        _runner.UndoPendingAsync(documentId, cancellationToken);
}
