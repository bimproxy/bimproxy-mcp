// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BIMproxy.Transport.Rpc;

/// <summary>Sends one-way JSON-RPC 2.0 notifications over the active connection without blocking the caller.</summary>
public interface IJsonRpcNotificationSender
{
    /// <summary>Enqueues a one-way JSON-RPC notification if the connection is still open.</summary>
    /// <param name="method">Notification method name.</param>
    /// <param name="parameters">Notification parameters.</param>
    void TrySendNotification(string method, JsonElement parameters);
}

/// <summary>Event arguments for an incoming one-way JSON-RPC 2.0 notification.</summary>
public sealed class JsonRpcNotificationEventArgs : EventArgs
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="method">Notification method name.</param>
    /// <param name="parameters">Notification parameters, or null.</param>
    public JsonRpcNotificationEventArgs(string method, JsonElement? parameters)
    {
        Method = method ?? throw new ArgumentNullException(nameof(method));
        Parameters = parameters;
    }

    /// <summary>Gets the notification method name.</summary>
    public string Method { get; }

    /// <summary>Gets the notification parameters, or null.</summary>
    public JsonElement? Parameters { get; }
}

/// <summary>Handles incoming JSON-RPC requests of an authenticated connection.</summary>
public interface IJsonRpcRequestHandler
{
    /// <summary>Handles one request.</summary>
    /// <param name="method">Method name.</param>
    /// <param name="parameters">Parameters, or null.</param>
    /// <param name="cancellationToken">Cancelled when the peer cancels the request or the connection closes.</param>
    /// <returns>The JSON result.</returns>
    /// <exception cref="JsonRpcException">To return a specific JSON-RPC error.</exception>
    Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken);
}

/// <summary>
/// Optional extension of <see cref="IJsonRpcRequestHandler"/> that receives the calling connection's
/// <see cref="IJsonRpcNotificationSender"/> so the handler can emit progress notifications for that request.
/// </summary>
public interface IJsonRpcContextualRequestHandler : IJsonRpcRequestHandler
{
    /// <summary>Handles one request with access to the calling connection's notification sender.</summary>
    /// <param name="method">Method name.</param>
    /// <param name="parameters">Parameters, or null.</param>
    /// <param name="notifications">Sender for one-way notifications on the calling connection.</param>
    /// <param name="cancellationToken">Cancelled when the peer cancels the request or the connection closes.</param>
    /// <returns>The JSON result.</returns>
    /// <exception cref="JsonRpcException">To return a specific JSON-RPC error.</exception>
    Task<JsonElement> HandleAsync(
        string method,
        JsonElement? parameters,
        IJsonRpcNotificationSender notifications,
        CancellationToken cancellationToken);
}
