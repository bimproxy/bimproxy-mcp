// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Core;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Execution;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Revit.Hosting;

/// <summary>
/// Lifecycle of the IPC endpoint of this Revit session: generates the token and pipe name, publishes the
/// session file (current user only), serves the pipe, and removes the session file on shutdown.
/// </summary>
public sealed partial class AddinHost : IDisposable
{
    private readonly HostIdentity _identity;
    private readonly IpcRequestHandler _handler;
    private readonly IActivityFeed _activity;
    private readonly BimproxyLimits _limits;
    private readonly SessionStore _sessions;
    private readonly ILogger<AddinHost> _logger;
    private readonly McpSessionTracker? _sessionTracker;
    private readonly BIMproxy.Revit.Expert.ExpertSession? _expertSession;
    private readonly CancellationTokenSource _stop = new();
    private PipeHost? _pipeHost;
    private readonly object _stopLock = new();
    private bool _stopped;
    private bool _disposed;
    private Task? _run;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="identity">Host identity.</param>
    /// <param name="handler">Request handler.</param>
    /// <param name="activity">Activity feed.</param>
    /// <param name="limits">Limits.</param>
    /// <param name="sessions">Session store.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="sessionTracker">Optional session tracker for MCP-session-scoped one-shot reveals.</param>
    /// <param name="expertSession">Optional expert mode session: it receives the session token that seals compiled scripts.</param>
    public AddinHost(HostIdentity identity, IpcRequestHandler handler, IActivityFeed activity, BimproxyLimits limits, SessionStore sessions, ILogger<AddinHost> logger, McpSessionTracker? sessionTracker = null, BIMproxy.Revit.Expert.ExpertSession? expertSession = null)
    {
        _expertSession = expertSession;
        _identity = identity;
        _handler = handler;
        _activity = activity;
        _limits = limits;
        _sessions = sessions;
        _logger = logger;
        _sessionTracker = sessionTracker;
    }

    /// <summary>Starts serving. Cheap: the accept loop runs on the thread pool.</summary>
    public void Start()
    {
        // A connection must never be served while Revit closes: the UI it would update is being destroyed.
        if (_run is not null || _stopped || ShutdownState.IsShuttingDown)
        {
            return;
        }

        string token = SessionTokens.GenerateToken();
        _expertSession?.SetToken(token);
        string pipeName = SessionTokens.GeneratePipeName(_identity.ProcessId);
        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "revit", _identity.RevitVersion, _identity.BimproxyVersion, _identity.InstanceId),
                MaxMessageBytes = _limits.MaxMessageBytes,
                HandshakeTimeout = _limits.HandshakeTimeout,
            },
            _handler,
            _logger);
        host.ConnectionCountChanged += (_, count) =>
        {
            if (!ShutdownState.IsShuttingDown)
            {
                _activity.ReportConnections(count);
            }
        };
        host.ConnectionClosed += (_, args) => _handler.OnConnectionClosed(args.ConnectionId);
        if (_sessionTracker is not null)
        {
            host.ConnectionOpened += (_, args) => _sessionTracker.OnConnectionOpened(args.ConnectionId, args.ClientName);
            host.ConnectionClosed += (_, args) => _sessionTracker.OnConnectionClosed(args.ConnectionId);
        }

        _pipeHost = host;

        _sessions.Publish(new SessionInfo(
            SessionInfo.CurrentSchemaVersion,
            _identity.InstanceId,
            pipeName,
            token,
            _identity.ProcessId,
            _identity.ProcessStartTimeUtc,
            "revit",
            _identity.RevitVersion,
            IpcProtocol.Version));

        _run = Task.Run(() => RunSupervisedAsync(host), CancellationToken.None);
        LogStarted(_logger, _identity.RevitVersion);
    }

    /// <summary>Sends a JSON-RPC request to all connected MCP server clients.</summary>
    /// <param name="method">Method name.</param>
    /// <param name="parameters">Parameters payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Number of clients that acknowledged the request.</returns>
    public Task<int> SendRequestToAllAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        PipeHost? host = _pipeHost;
        return host is null
            ? Task.FromResult(0)
            : host.SendRequestToAllAsync(method, parameters, cancellationToken);
    }

    /// <summary>
    /// Stops accepting connections, closes the served ones and removes the session file. Idempotent. Called first when
    /// Revit closes, before any UI is disposed.
    /// </summary>
    public void Stop()
    {
        lock (_stopLock)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
        }

        _stop.Cancel();
        try
        {
            // Let the accept loop observe the cancellation before its token source is disposed.
            _ = _run?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException ex)
        {
            LogRunFaulted(_logger, ex.GetBaseException().GetType().Name);
        }

        try
        {
            _sessions.Remove(_identity.InstanceId);
        }
        catch (System.IO.IOException ex)
        {
            LogCleanupFailed(_logger, ex.GetType().Name);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Stop();
        lock (_stopLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _stop.Dispose();
    }

    private async Task RunSupervisedAsync(PipeHost host)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await host.RunAsync(_stop.Token).ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // The accept loop must never die silently inside Revit: log and restart it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogRunFaulted(_logger, ex.GetType().Name);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(EventId = 4003, Level = LogLevel.Error, Message = "The BIMproxy IPC accept loop faulted and is restarted ({ExceptionType})")]
    private static partial void LogRunFaulted(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 4001, Level = LogLevel.Information, Message = "BIMproxy IPC host started for Revit {RevitVersion}")]
    private static partial void LogStarted(ILogger logger, string revitVersion);

    [LoggerMessage(EventId = 4002, Level = LogLevel.Warning, Message = "Could not remove the session file: {Reason}")]
    private static partial void LogCleanupFailed(ILogger logger, string reason);
}

/// <summary>Re-arms all connected MCP server circuit breakers over the add-in IPC pipe and clears the window state.</summary>
internal sealed class AddinCircuitBreakerRearmer : ICircuitBreakerRearmer
{
    private readonly AddinHost _host;
    private readonly CircuitBreakerMonitor _monitor;

    public AddinCircuitBreakerRearmer(AddinHost host, CircuitBreakerMonitor monitor)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
    }

    public async Task<bool> RearmAsync(CancellationToken cancellationToken)
    {
        bool wasOpen = _monitor.IsOpen;
        _monitor.Clear();
        using JsonDocument empty = JsonDocument.Parse("{}");
        int acknowledged = await _host.SendRequestToAllAsync(
            CircuitBreakerProtocol.RearmMethod,
            empty.RootElement.Clone(),
            cancellationToken).ConfigureAwait(false);
        return wasOpen || acknowledged > 0;
    }
}
