// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Reads and resets the write state between integration tests (<c>pending</c>, <c>resetWriteWindow</c>, <c>undoLast</c>).</summary>
internal sealed class DevWriteStateMethods
{
    private readonly IRevitExecutor _queue;
    private readonly BIMproxy.Core.Writes.PendingChanges _pending;
    private readonly WriteSafetyState _safety;

    public DevWriteStateMethods(IRevitExecutor queue, BIMproxy.Core.Writes.PendingChanges pending, WriteSafetyState safety)
    {
        _queue = queue;
        _pending = pending;
        _safety = safety;
    }

    /// <summary>Reads the pending set of a document (<c>state</c>, the default) or keeps it (<c>keep</c>).</summary>
    public DevPendingResult HandlePending(DevPendingParams request)
    {
        string documentId = request.DocumentId ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'documentId' is required.");
        if (string.Equals(request.Action, "keep", StringComparison.Ordinal))
        {
            _pending.Keep(documentId);
        }

        BIMproxy.Core.Writes.PendingChangesState state = _pending.GetState(documentId);
        IReadOnlyList<BIMproxy.Core.Writes.PendingEntry> entries = _pending.GetEntries(documentId);
        return new DevPendingResult(
            state.ActionCount,
            state.ElementCount,
            state.CanUndoAll,
            state.BlockedReason.ToString(),
            state.BlockingCallId,
            [.. entries.Select(static e => e.CallId)]);
    }

    /// <summary>Forgets the cumulative deletion and modification window so one test cannot affect the next.</summary>
    public DevCloseDocumentResult ResetWriteWindow()
    {
        _safety.Cumulative.ClearAll();
        return new DevCloseDocumentResult(true);
    }

    public async Task<UndoLastResult> UndoLastAsync(CancellationToken cancellationToken)
    {
        var undone = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<DocumentChangedEventArgs>? handler = null;
        string? targetDocumentId = null;

        await _queue.InvokeAsync(
            (app, _) =>
            {
                Document doc = app.ActiveUIDocument?.Document
                    ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No active document is open.");
                WorkingCopy.Ensure(doc);
                targetDocumentId = DocumentResolver.GetId(doc);
                RevitCommandId undoCommand = RevitCommandId.LookupPostableCommandId(PostableCommand.Undo)
                    ?? throw new JsonRpcException(JsonRpcErrorCodes.InternalError, "Revit Undo command is unavailable.");
                if (!app.CanPostCommand(undoCommand))
                {
                    throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Revit cannot post Undo in the current state.");
                }

                handler = (_, e) =>
                {
                    Document? changed = e.GetDocument();
                    if (changed is null || !string.Equals(DocumentResolver.GetId(changed), targetDocumentId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (e.Operation == Autodesk.Revit.DB.Events.UndoOperation.TransactionUndone)
                    {
                        _ = undone.TrySetResult(e.GetTransactionNames().ToArray());
                    }
                };
                app.Application.DocumentChanged += handler;
                app.PostCommand(undoCommand);
                return 0;
            },
            cancellationToken).ConfigureAwait(false);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            using (timeoutCts.Token.Register(() => undone.TrySetCanceled(timeoutCts.Token)))
            {
                string[] names = await undone.Task.ConfigureAwait(false);
                return new UndoLastResult(names);
            }
        }
        finally
        {
            if (handler is not null)
            {
                await _queue.InvokeAsync(
                    (app, _) =>
                    {
                        app.Application.DocumentChanged -= handler;
                        return 0;
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}

internal sealed record DevPendingParams(string? DocumentId = null, string? Action = null);

internal sealed record DevPendingResult(
    int ActionCount,
    int ElementCount,
    bool CanUndoAll,
    string BlockedReason,
    string? BlockingCallId,
    IReadOnlyList<string> CallIds);

internal sealed record UndoLastResult(IReadOnlyList<string> TransactionNames);
#endif
