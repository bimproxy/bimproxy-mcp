// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.Tools;

/// <summary>
/// Dispatches user-initiated History "Undo" button clicks through <see cref="ToolDispatcher"/> so the undo runs on Revit's
/// main thread, obeys the full write pipeline, and is recorded in the audit journal.
/// </summary>
public sealed class UndoActionRunner : IUndoActionRunner
{
    private readonly ToolDispatcher _dispatcher;
    private readonly IUndoStore _undoStore;
    private readonly ApprovalStateMachine? _approvals;

    /// <summary>Initializes a new instance.</summary>
    public UndoActionRunner(ToolDispatcher dispatcher, IUndoStore undoStore, ApprovalStateMachine? approvals = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _undoStore = undoStore ?? throw new ArgumentNullException(nameof(undoStore));
        _approvals = approvals;
    }

    /// <inheritdoc />
    public async Task<UndoUiOutcome> UndoAsync(string callId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            return new UndoUiOutcome(false, ErrorCodes.InvalidArguments, "Missing call id.");
        }

        UndoRecord? record = _undoStore.TryGet(callId);

        // The user clicked Undo in the BIMproxy window.
        var argsObj = new Dictionary<string, object?>
        {
            ["callId"] = callId,
            ["confirm"] = true,
        };
        if (record is not null && !string.IsNullOrEmpty(record.DocumentId))
        {
            argsObj["documentId"] = record.DocumentId;
        }

        return await DispatchAsync(argsObj, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<UndoUiOutcome> UndoPendingAsync(string documentId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return new UndoUiOutcome(false, ErrorCodes.InvalidArguments, "Missing document id.");
        }

        // Same path as the undo of one action: the click on Undo all is the confirmation and the approval.
        var argsObj = new Dictionary<string, object?>
        {
            ["scope"] = UndoScopes.Pending,
            ["confirm"] = true,
            ["documentId"] = documentId,
        };
        return await DispatchAsync(argsObj, cancellationToken).ConfigureAwait(false);
    }

    private async Task<UndoUiOutcome> DispatchAsync(Dictionary<string, object?> argsObj, CancellationToken cancellationToken)
    {
        JsonElement argsJson;
        using (JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(argsObj)))
        {
            argsJson = doc.RootElement.Clone();
        }

        string undoCallId = "ui-undo-" + Guid.NewGuid().ToString("N");
        _approvals?.GrantUserInitiated(undoCallId, UndoActionTool.Name);
        var call = new ToolCallParams(UndoActionTool.Name, argsJson, undoCallId, "BIMproxy UI");
        ToolCallResult result = await _dispatcher.CallAsync(call, cancellationToken).ConfigureAwait(false);
        if (!result.IsError)
        {
            return new UndoUiOutcome(true);
        }

        string? errorCode = null;
        string? message = null;
        if (result.Content.Count > 0 && !string.IsNullOrEmpty(result.Content[0].Text))
        {
            try
            {
                using JsonDocument errDoc = JsonDocument.Parse(result.Content[0].Text!);
                if (errDoc.RootElement.TryGetProperty("error", out JsonElement err))
                {
                    if (err.TryGetProperty("code", out JsonElement codeEl))
                    {
                        errorCode = codeEl.GetString();
                    }

                    if (err.TryGetProperty("message", out JsonElement msgEl))
                    {
                        message = msgEl.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                // Best-effort parsing of structured error message for UI display.
            }
        }

        return new UndoUiOutcome(false, errorCode ?? ErrorCodes.UndoConflict, message);
    }
}
