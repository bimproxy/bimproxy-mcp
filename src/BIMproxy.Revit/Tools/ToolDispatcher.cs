// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core;
using BIMproxy.Core.Access;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Idempotency;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.Hosting;
using Microsoft.Extensions.Logging;
using ActivityEvent = BIMproxy.Core.Activity.ActivityEvent;

namespace BIMproxy.Revit.Tools;

/// <summary>
/// Runs a tool call end to end inside the add-in: lookup, Revit queue, error mapping, audit journal, activity feed. Every call,
/// successful or not, produces exactly one audit entry containing the exact content returned to the AI.
/// </summary>
public sealed partial class ToolDispatcher
{
    private const int JsonRpcEnvelopeHeadroomBytes = 256;

    private readonly Dictionary<string, IRevitToolHandler> _handlers;
    private readonly IRevitExecutor _queue;
    private readonly IAuditJournal _journal;
    private readonly IActivityFeed _activity;
    private readonly IAiAccessGate _accessGate;
    private readonly ILogger<ToolDispatcher> _logger;
    private readonly string _sessionId;
    private readonly IEgressFilterFactory _egress;
    private readonly ActiveProjectTracker _active;
    private readonly BimproxyLimits _limits;
    private readonly IdempotencyCoordinator? _idempotency;
    private readonly ActiveCallCanceller _canceller;
    private readonly OneShotRevealStore? _reveals;
    private readonly AwaitingApprovalCalls? _awaiting;

    /// <summary>Initializes a new instance.</summary>
    public ToolDispatcher(IEnumerable<IRevitToolHandler> handlers, IRevitExecutor queue, IAuditJournal journal, IActivityFeed activity, IAiAccessGate accessGate, HostIdentity session, IEgressFilterFactory egress, ActiveProjectTracker active, BimproxyLimits limits, ILogger<ToolDispatcher> logger, IIdempotencyStore? idempotencyStore = null, ActiveCallCanceller? canceller = null, OneShotRevealStore? reveals = null, AwaitingApprovalCalls? awaiting = null)
    {
        _handlers = handlers.ToDictionary(h => h.Descriptor.Name, StringComparer.Ordinal);
        _queue = queue;
        _journal = journal;
        _activity = activity;
        _accessGate = accessGate;
        _sessionId = session.InstanceId;
        _egress = egress;
        _active = active;
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _logger = logger;
        _idempotency = idempotencyStore is null ? null : new IdempotencyCoordinator(idempotencyStore, EgressFilter.ForServer());
        _canceller = canceller ?? new ActiveCallCanceller();
        _reveals = reveals;
        _awaiting = awaiting;
    }

    /// <summary>Executes a call.</summary>
    public async Task<ToolCallResult> CallAsync(
        ToolCallParams call,
        CancellationToken cancellationToken,
        Action<int, int>? onProgress = null,
        string? mcpSessionId = null)
    {
        if (call is null)
        {
            throw new ArgumentNullException(nameof(call));
        }
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        Publish(call, ActivityState.Received, null, null);

        if (AiAccessGate.Evaluate(_accessGate) is { } refused)
        {
            _handlers.TryGetValue(call.Tool, out IRevitToolHandler? refusedHandler);
            ToolCallResult denied = ErrorFilter().Failure(refused, call.CallId);
            Finish(call, refusedHandler, started, clock, denied, refused.Code, null, approval: "refused-access-off");
            return denied;
        }

        if (!_handlers.TryGetValue(call.Tool, out IRevitToolHandler? handler))
        {
            ToolCallResult unknown = ErrorFilter().Failure(new BimproxyException(ErrorCodes.ToolNotFound, "Unknown tool.", "Call tools/list to see the available tools."), call.CallId);
            Finish(call, null, started, clock, unknown, ErrorCodes.ToolNotFound, null);
            return unknown;
        }

        bool isWrite = handler.Descriptor.Risk is Contracts.Tools.RiskLevel.Write or Contracts.Tools.RiskLevel.Destructive or Contracts.Tools.RiskLevel.Script;
        // Modules answer from a store that the user also changes: never from an earlier answer.
        if (_idempotency is not null && isWrite && !string.Equals(handler.Descriptor.Name, Contracts.Tools.Expert.ManageScriptModulesTool.Name, StringComparison.Ordinal))
        {
            // The coordinator may answer without running the handler (replay, idempotency_conflict, invalid key, result of a
            // concurrent identical call): such a call is journaled here, so that every call produces exactly one audit entry.
            bool executed = false;
            try
            {
                ToolCallResult coordinated = await _idempotency.ExecuteAsync(
                    call.Tool,
                    call.Arguments,
                    call.CallId,
                    ct =>
                    {
                        executed = true;
                        return ExecuteHandlerCoreAsync(call, handler, isWrite, started, clock, onProgress, mcpSessionId, ct);
                    },
                    cancellationToken,
                    (handler.Descriptor.LongRunning ? _limits.LongCallTimeout : _limits.CallTimeout) + TimeSpan.FromMinutes(1),
                    ReadDocumentScope(call.Arguments) ?? _active.Current).ConfigureAwait(false);
                if (!executed)
                {
                    Finish(call, handler, started, clock, coordinated, ErrorCodeOf(coordinated), null, approval: coordinated.IsError ? "direct" : "replayed");
                }
                else if (!coordinated.IsError && string.Equals(call.Tool, UndoActionTool.Name, StringComparison.Ordinal))
                {
                    // A change repeated after an undo is a new change, not a replay of the one that was undone.
                    _idempotency.InvalidateAutoKeys();
                }

                return coordinated;
            }
            catch (OperationCanceledException) when (!executed)
            {
                ToolCallResult cancelled = ErrorFilter().Failure(new BimproxyException(ErrorCodes.Cancelled, "The call was cancelled."), call.CallId);
                Finish(call, handler, started, clock, cancelled, ErrorCodes.Cancelled, null);
                throw;
            }
        }

        return await ExecuteHandlerCoreAsync(call, handler, isWrite, started, clock, onProgress, mcpSessionId, cancellationToken).ConfigureAwait(false);
    }

    private static string? ReadDocumentScope(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("documentId", out JsonElement id)
        && id.ValueKind == JsonValueKind.String
        && !string.IsNullOrEmpty(id.GetString())
            ? id.GetString()
            : null;

    private async Task<ToolCallResult> ExecuteHandlerCoreAsync(
        ToolCallParams call,
        IRevitToolHandler handler,
        bool isWrite,
        DateTimeOffset started,
        Stopwatch clock,
        Action<int, int>? onProgress,
        string? mcpSessionId,
        CancellationToken cancellationToken)
    {
        using CallCancellationRegistration? localCancel = isWrite ? _canceller.Register(call.CallId, cancellationToken) : null;
        CancellationToken effectiveToken = localCancel?.Token ?? cancellationToken;
        ActivityState runningState = isWrite ? ActivityState.Modifying : ActivityState.Reading;

        ToolOutcome? outcome = null;
        string? errorCode = null;
        string? errorSite = null;
        ToolCallResult result;
        long generation = _active.Generation;
        try
        {
            Publish(call, ActivityState.Queued, null, null);
            Action<int, int> reportProgress = (done, total) =>
            {
                Publish(call, runningState, null, null, progressCurrent: done, progressTotal: total);
                onProgress?.Invoke(done, total);
            };
            outcome = await _queue.InvokeAsync(
                (app, token) =>
                {
                    Publish(call, runningState, null, null);
                    CheckExpectedActiveDocument(app, call);
                    return handler.Execute(app, call.Arguments, call.CallId, token, reportProgress, mcpSessionId);
                },
                effectiveToken,
                onWaiting: cause => Publish(call, ActivityState.WaitingForRevit, null, null, cause)).ConfigureAwait(false);
            result = outcome.Result;
        }
        catch (BimproxyException ex)
        {
            if (IsAwaitingRevitApproval(ex))
            {
                // Server will display the approval card and wait off Revit's main thread. Do not log a premature failure or
                // consume one-shot reveals; the final outcome is journaled when approved+applied, refused, or timed out.
                _awaiting?.Remember(call.CallId, new AwaitingApprovalCall(
                    ScriptJournal.RedactArguments(call.Tool, call.Arguments.GetRawText()),
                    DocumentIdOf(call.Arguments),
                    _active.Current,
                    call.ClientName));
                return ErrorFilter().Failure(ex, call.CallId);
            }

            _ = _reveals?.ConsumeForNextResponse(mcpSessionId, null);
            errorCode = ex.Code;
            if (ex.InnerException is { } cause && string.Equals(ex.Code, ErrorCodes.InternalError, StringComparison.Ordinal))
            {
                LogToolFailure(_logger, TypeName(cause), call.Tool, call.CallId);
                LogToolFrames(_logger, call.Tool, call.CallId, ErrorSite.Frames(ex));
                errorSite = ErrorSite.Describe(ex);
            }
            else if (ex.InnerException is { } refusal)
            {
                LogToolRefusal(_logger, call.Tool, call.CallId, TypeName(refusal), ex.Code);
            }

            result = FailureOf(ex, call.CallId, documentResolved: _active.Generation != generation);
        }
        catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
        {
            _ = _reveals?.ConsumeForNextResponse(mcpSessionId, null);
            errorCode = ErrorCodes.Cancelled;
            result = ErrorFilter().Failure(new BimproxyException(ErrorCodes.Cancelled, "The call was cancelled."), call.CallId);
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            // A refusal of the Revit API that no handler anticipated is a failure of the request, not a bug: actionable.
            _ = _reveals?.ConsumeForNextResponse(mcpSessionId, null);
            BimproxyException refusal = RevitRefusal.ToException(ex);
            errorCode = refusal.Code;
            result = ErrorFilter().Failure(refusal, call.CallId);
        }
#pragma warning disable CA1031 // Bugs are logged with the correlation id and reported as internal_error, never swallowed silently.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _ = _reveals?.ConsumeForNextResponse(mcpSessionId, null);
            LogToolFailure(_logger, TypeName(ex), call.Tool, call.CallId);
            LogToolFrames(_logger, call.Tool, call.CallId, ErrorSite.Frames(ex));
            errorSite = ErrorSite.Describe(ex);
            errorCode = ErrorCodes.InternalError;
            result = ErrorFilter().InternalError(call.CallId);
        }

        string responseJson = JsonSerializer.Serialize(result, ContractsJsonContext.Default.ToolCallResult);
        if (Encoding.UTF8.GetByteCount(responseJson) + JsonRpcEnvelopeHeadroomBytes > _limits.MaxMessageBytes)
        {
            errorCode = ErrorCodes.LimitExceeded;
            result = ErrorFilter().Failure(
                new BimproxyException(
                    ErrorCodes.LimitExceeded,
                    "The response is too large.",
                    "Use a smaller 'limit' or select fewer fields."),
                call.CallId);
            responseJson = JsonSerializer.Serialize(result, ContractsJsonContext.Default.ToolCallResult);
        }

        Finish(call, handler, started, clock, result, errorCode, outcome, approval: outcome?.Approval ?? ScriptJournal.ApprovalLabelFor(errorCode) ?? "direct", responseJson: responseJson, errorSite: errorSite);
        return result;
    }

    /// <summary>
    /// Refuses a live write when the active document is no longer the one the server last saw (nothing is changed). The
    /// server sends the id only for a write that names no document and is not a dry run.
    /// </summary>
    private static void CheckExpectedActiveDocument(Autodesk.Revit.UI.UIApplication app, ToolCallParams call)
    {
        if (string.IsNullOrEmpty(call.ExpectedActiveDocumentId) || !string.IsNullOrEmpty(DocumentIdOf(call.Arguments)))
        {
            return;
        }

        Autodesk.Revit.DB.Document? active = app.ActiveUIDocument?.Document;
        if (active is null)
        {
            return;
        }

        string activeId = BIMproxy.Revit.Documents.DocumentResolver.GetId(active);
        if (string.Equals(activeId, call.ExpectedActiveDocumentId, StringComparison.Ordinal))
        {
            return;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "The active Revit document changed since your last call; nothing was changed.",
            "Pass 'documentId' to target the intended document (see list_documents; the active one is now '" + activeId + "'), or ask the user which document to modify, then retry.",
            ErrorDetails.Technical(("tool", call.Tool), ("activeDocumentId", activeId), ("previousDocumentId", call.ExpectedActiveDocumentId!)));
    }

    private static string? ErrorCodeOf(ToolCallResult result)
    {
        if (!result.IsError || result.Content.Count == 0 || string.IsNullOrEmpty(result.Content[0].Text))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(result.Content[0].Text!);
            return document.RootElement.TryGetProperty("error", out JsonElement error)
                && error.TryGetProperty("code", out JsonElement code)
                && code.ValueKind == JsonValueKind.String
                    ? code.GetString()
                    : ErrorCodes.InternalError;
        }
        catch (JsonException)
        {
            return ErrorCodes.InternalError;
        }
    }

    // The document the arguments name (a technical id, never a title), or null for the active document.
    private static string? DocumentIdOf(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("documentId", out JsonElement id)
        && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;

    private static bool IsAwaitingRevitApproval(BimproxyException ex) =>
        string.Equals(ex.Code, ErrorCodes.ConfirmationRequired, StringComparison.Ordinal)
        && ex.Details is not null
        && ex.Details.TryGetValue("approvalTarget", out ModelText target)
        && string.Equals(target.Value, ApprovalProtocol.RevitApprovalTarget, StringComparison.Ordinal);

    private void Finish(ToolCallParams call, IRevitToolHandler? handler, DateTimeOffset started, Stopwatch clock, ToolCallResult result, string? errorCode, ToolOutcome? outcome, string approval = "direct", string? responseJson = null, string? errorSite = null)
    {
        clock.Stop();
        _ = _awaiting?.Take(call.CallId);
        _journal.Append(new AuditEntry
        {
            Timestamp = started,
            SessionId = _sessionId,
            CallId = call.CallId,
            ClientName = call.ClientName,
            Tool = call.Tool,
            ToolVersion = handler?.Descriptor.Version ?? 0,
            Risk = handler?.Descriptor.Risk.ToString() ?? "Unknown",
            Approval = approval,
            DocumentId = outcome?.Document?.DocumentId,
            DocumentTitle = AuditTitleOf(outcome),
            ArgumentsJson = ScriptJournal.RedactArguments(call.Tool, call.Arguments.GetRawText()),
            ResponseJson = responseJson ?? JsonSerializer.Serialize(result, ContractsJsonContext.Default.ToolCallResult),
            IsError = result.IsError,
            ErrorCode = errorCode,
            ErrorSite = errorSite,
            AffectedElements = outcome?.AffectedElements ?? Array.Empty<ElementRef>(),
            DurationMs = clock.ElapsedMilliseconds,
            PrivacyLevel = outcome?.PrivacyLevel ?? ErrorFilter().LevelName,
            ProjectKey = outcome?.ProjectKey ?? _active.Current,
            ChainId = string.IsNullOrEmpty(call.ChainId) ? null : call.ChainId,
            ChainStep = string.IsNullOrEmpty(call.ChainId) ? null : call.ChainStep,
            ChainDefinitionJson = string.IsNullOrEmpty(call.ChainId) || string.IsNullOrEmpty(call.ChainDefinition) ? null : call.ChainDefinition,
        });

        ActivityState state = errorCode switch
        {
            null => ActivityState.Completed,
            ErrorCodes.Cancelled => ActivityState.Cancelled,
            _ => ActivityState.Failed,
        };
        Publish(call, state, clock.Elapsed, errorCode);
        LogToolCompleted(_logger, call.Tool, call.CallId, clock.ElapsedMilliseconds, errorCode ?? "ok");
    }

    // The journal (and its exports) never holds the real title: it stores the alias the AI saw (FILE_n).
    private string? AuditTitleOf(ToolOutcome? outcome)
    {
        string? title = outcome?.Document?.Title.Value;
        if (string.IsNullOrEmpty(title) || outcome?.ProjectKey is null)
        {
            return null;
        }

        return _egress.ForProject(outcome.ProjectKey).AliasOf(title!, Aliases.File);
    }

    // Errors may carry model text in details: they use the alias table of the project the failing call resolved to.
    private ToolCallResult FailureOf(BimproxyException exception, string correlationId, bool documentResolved)
    {
        if (documentResolved || exception.Details is null || exception.Details.Count == 0)
        {
            return ErrorFilter().Failure(exception, correlationId);
        }

        IReadOnlyDictionary<string, ModelText> masked = ErrorDetails.ForUnresolvedDocument(exception.Details);
        var error = new ToolError(exception.Code, exception.Message, exception.Hint, masked, correlationId);
        return EgressFilter.ForServer().Error(error);
    }

    // The server marks only its own active-document check as internal. Anything else claiming to be internal is ignored: a
    // write is never hidden.
    private static bool IsInternalCall(ToolCallParams call) =>
        call.Internal && string.Equals(call.Tool, ListDocumentsTool.Name, StringComparison.Ordinal);

    private EgressFilter ErrorFilter() => _egress.ForProject(_active.Current);

    private void Publish(
        ToolCallParams call,
        ActivityState state,
        TimeSpan? duration,
        string? errorCode,
        string? cause = null,
        int? progressCurrent = null,
        int? progressTotal = null) =>
        _activity.Publish(new ActivityEvent(call.CallId, call.Tool, state, DateTimeOffset.UtcNow, duration, errorCode, cause, progressCurrent, progressTotal, call.ClientName, IsInternalCall(call)));

    private static string TypeName(Exception exception) => exception.GetType().FullName ?? exception.GetType().Name;

    [LoggerMessage(EventId = 3001, Level = LogLevel.Information, Message = "Tool {Tool} call {CallId} finished in {DurationMs} ms: {Outcome}")]
    private static partial void LogToolCompleted(ILogger logger, string tool, string callId, long durationMs, string outcome);

    // Revit's messages can quote element, family or project names: the log holds the exception type and the error code only.
    [LoggerMessage(EventId = 3003, Level = LogLevel.Warning, Message = "Tool {Tool} call {CallId} refused by Revit: {ExceptionType}, error {ErrorCode}")]
    private static partial void LogToolRefusal(ILogger logger, string tool, string callId, string exceptionType, string errorCode);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Error, Message = "Tool {Tool} call {CallId} failed with an unexpected {ExceptionType}")]
    private static partial void LogToolFailure(ILogger logger, string exceptionType, string tool, string callId);

    [LoggerMessage(EventId = 3004, Level = LogLevel.Error, Message = "Tool {Tool} call {CallId} failure site: {Frames}")]
    private static partial void LogToolFrames(ILogger logger, string tool, string callId, string frames);
}
