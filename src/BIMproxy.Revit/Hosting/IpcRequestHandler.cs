// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Tools;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Hosting;

/// <summary>Routes authenticated IPC requests to the tool dispatcher and host services.</summary>
public sealed class IpcRequestHandler : IJsonRpcContextualRequestHandler
{
    private readonly ToolDispatcher _dispatcher;
    private readonly IRevitExecutor _queue;
    private readonly HostIdentity _identity;
    private readonly CircuitBreakerMonitor? _circuitBreakerMonitor;
    private readonly IActivityFeed? _activityFeed;
    private readonly ApprovalStateMachine? _approvals;
    private readonly McpSessionTracker? _sessionTracker;
    private readonly IDevRequestHandler? _dev;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="dispatcher">Tool dispatcher.</param>
    /// <param name="queue">Revit queue.</param>
    /// <param name="identity">Host identity.</param>
    /// <param name="circuitBreakerMonitor">Optional circuit breaker state monitor mirrored in the window.</param>
    /// <param name="activityFeed">Optional live activity feed for reporting circuit breaker events.</param>
    /// <param name="approvals">Optional approval state machine for "Approve in Revit" mode.</param>
    /// <param name="sessionTracker">Optional MCP session tracker for one-shot alias reveals.</param>
    /// <param name="dev">Development commands; registered in Debug builds only.</param>
    public IpcRequestHandler(
        ToolDispatcher dispatcher,
        IRevitExecutor queue,
        HostIdentity identity,
        CircuitBreakerMonitor? circuitBreakerMonitor = null,
        IActivityFeed? activityFeed = null,
        ApprovalStateMachine? approvals = null,
        McpSessionTracker? sessionTracker = null,
        IDevRequestHandler? dev = null)
    {
        _dispatcher = dispatcher;
        _queue = queue;
        _identity = identity;
        _circuitBreakerMonitor = circuitBreakerMonitor;
        _activityFeed = activityFeed;
        _approvals = approvals;
        _sessionTracker = sessionTracker;
        _dev = dev;
    }

    /// <summary>Cancels the approvals still waiting for a server connection that just closed.</summary>
    /// <param name="connectionId">Closed connection identifier.</param>
    public void OnConnectionClosed(string connectionId) => _ = _approvals?.CancelFromConnection(connectionId);

    /// <inheritdoc />
    public Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken) =>
        HandleCoreAsync(method, parameters, null, cancellationToken);

    /// <inheritdoc />
    public Task<JsonElement> HandleAsync(
        string method,
        JsonElement? parameters,
        IJsonRpcNotificationSender notifications,
        CancellationToken cancellationToken) =>
        HandleCoreAsync(method, parameters, notifications, cancellationToken);

    private async Task<JsonElement> HandleCoreAsync(
        string method,
        JsonElement? parameters,
        IJsonRpcNotificationSender? notifications,
        CancellationToken cancellationToken)
    {
        switch (method)
        {
            case IpcProtocol.ToolsCallMethod:
                ToolCallParams call = Read(parameters, ContractsJsonContext.Default.ToolCallParams);
                string? mcpSessionId = (notifications as JsonRpcConnection)?.ConnectionId;
                _sessionTracker?.RecordToolCallSession(mcpSessionId, call.ClientName);
                Action<int, int>? onProgress = notifications is null
                    ? null
                    : (done, total) =>
                    {
                        JsonElement payload = JsonSerializer.SerializeToElement(
                            new ProgressParams(call.CallId, done, total),
                            ContractsJsonContext.Default.ProgressParams);
                        notifications.TrySendNotification(IpcProtocol.ProgressMethod, payload);
                    };
                ToolCallResult result = await _dispatcher.CallAsync(call, cancellationToken, onProgress, mcpSessionId).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(result, ContractsJsonContext.Default.ToolCallResult);

            case IpcProtocol.HostStatusMethod:
                HostStatusResult status = await _queue.InvokeAsync((app, _) => GetStatus(app), cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(status, ContractsJsonContext.Default.HostStatusResult);

            case CircuitBreakerProtocol.StateMethod:
                CircuitBreakerStateNotification notification = Read(parameters, CircuitBreakerJsonContext.Default.CircuitBreakerStateNotification);
                HandleCircuitBreakerState(notification);
                return JsonSerializer.SerializeToElement(new CircuitBreakerAck(true), CircuitBreakerJsonContext.Default.CircuitBreakerAck);

            case ApprovalProtocol.RequestMethod:
                // Handled entirely off Revit's main thread so the UI shows the approval card without blocking Revit.
                ApprovalRequestMessage approvalRequest = Read(parameters, ApprovalJsonContext.Default.ApprovalRequestMessage);
                _approvals?.Submit(PendingApproval.FromMessage(approvalRequest) with
                {
                    OriginConnectionId = (notifications as JsonRpcConnection)?.ConnectionId,
                });
                return JsonSerializer.SerializeToElement(new ApprovalAck(true), ApprovalJsonContext.Default.ApprovalAck);

            case ApprovalProtocol.CancelMethod:
                ApprovalCancelMessage cancelRequest = Read(parameters, ApprovalJsonContext.Default.ApprovalCancelMessage);
                bool timedOut = string.Equals(cancelRequest.Reason, "timeout", StringComparison.OrdinalIgnoreCase);
                _ = _approvals?.Cancel(cancelRequest.ApprovalId, timedOut);
                return JsonSerializer.SerializeToElement(new ApprovalAck(true), ApprovalJsonContext.Default.ApprovalAck);

            default:
                if (_dev is not null && method.StartsWith(IpcProtocol.DevMethodPrefix, StringComparison.Ordinal))
                {
                    return await _dev.HandleAsync(method, parameters, cancellationToken).ConfigureAwait(false);
                }

                throw new JsonRpcException(JsonRpcErrorCodes.MethodNotFound, "Unknown method.");
        }
    }

    private void HandleCircuitBreakerState(CircuitBreakerStateNotification notification)
    {
        if (notification.IsOpen && CircuitBreakerTrip.FromNotification(notification) is { } trip)
        {
            _circuitBreakerMonitor?.ReportTrip(trip);
            _activityFeed?.Publish(new ActivityEvent(
                "circuit-" + trip.TripId,
                trip.Tool,
                ActivityState.Failed,
                trip.OpenedAtUtc,
                TimeSpan.Zero,
                ErrorCodes.CircuitOpen,
                trip.ReasonCode));
        }
        else if (!notification.IsOpen)
        {
            _circuitBreakerMonitor?.Clear();
        }
    }

    private HostStatusResult GetStatus(Autodesk.Revit.UI.UIApplication app)
    {
        Document? active = app.ActiveUIDocument?.Document;
        var documents = new List<HostDocumentStatus>();
        foreach (Document document in app.Application.Documents)
        {
            if (document.IsLinked)
            {
                continue;
            }

            documents.Add(new HostDocumentStatus(
                DocumentResolver.GetId(document),
                document.Title,
                document.PathName,
                document.IsModified,
                active is not null && document.Equals(active),
                document.IsFamilyDocument));
        }

        return new HostStatusResult("revit", _identity.RevitVersion, _identity.ProcessId, documents);
    }

    private static T Read<T>(JsonElement? parameters, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return parameters is { } value
                ? value.Deserialize(typeInfo) ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Missing parameters.")
                : throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Missing parameters.");
        }
        catch (JsonException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Invalid parameters.");
        }
    }
}

/// <summary>Handles development-only IPC methods (Debug builds). Never registered in Release builds.</summary>
public interface IDevRequestHandler
{
    /// <summary>Handles a development method.</summary>
    /// <param name="method">Method name.</param>
    /// <param name="parameters">Parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result.</returns>
    Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken);
}
