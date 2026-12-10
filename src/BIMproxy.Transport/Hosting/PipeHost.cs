// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Transport.Hosting;

/// <summary>Options of a <see cref="PipeHost"/>.</summary>
public sealed record PipeHostOptions
{
    /// <summary>Gets the pipe name.</summary>
    public required string PipeName { get; init; }

    /// <summary>Gets the session token clients must present.</summary>
    public required string Token { get; init; }

    /// <summary>Gets the hello result sent to authenticated clients.</summary>
    public required HelloResult Hello { get; init; }

    /// <summary>
    /// Gets the maximum number of simultaneous authenticated connections. When they are all taken, an authenticated newcomer
    /// closes the connection idle the longest (one with no call in flight) instead of waiting.
    /// </summary>
    public int MaxConnections { get; init; } = 16;

    /// <summary>
    /// Gets the minimum time a connection must have been idle before a newcomer may close it to take its slot. It protects a
    /// client that has just authenticated and is about to send its first call.
    /// </summary>
    public TimeSpan MinIdleBeforeEviction { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets the maximum message size.</summary>
    public int MaxMessageBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Gets the time a client has to authenticate.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the maximum time a single outgoing frame write may block before the connection is closed.</summary>
    public TimeSpan WriteTimeout { get; init; } = JsonRpcConnection.DefaultWriteTimeout;
}

/// <summary>
/// Server side of the IPC, run by the host (Revit add-in): accepts connections on a current-user-only pipe,
/// authenticates them with the session token and protocol version, then serves JSON-RPC requests.
/// </summary>
public sealed partial class PipeHost
{
    // The OS limit on the instances of one pipe name (NamedPipeServerStream accepts 1..254).
    private const int MaxPipeInstances = 254;

    // How often a newcomer waiting for a slot checks again for a connection that became idle.
    private static readonly TimeSpan SlotPollInterval = TimeSpan.FromMilliseconds(100);

    // How long a newcomer waits for the slot of the connection it just closed before it looks for another one.
    private static readonly TimeSpan EvictedSlotWait = TimeSpan.FromSeconds(2);

    private readonly PipeHostOptions _options;
    private readonly IJsonRpcRequestHandler _handler;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<long, JsonRpcConnection> _activeConnections = new();
    private long _nextConnectionKey;
    private int _connections;
    private int _slotsExhausted;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="options">Options.</param>
    /// <param name="handler">Handler of authenticated requests.</param>
    /// <param name="logger">Logger.</param>
    public PipeHost(PipeHostOptions options, IJsonRpcRequestHandler handler, ILogger logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Raised with the new number of authenticated connections.</summary>
    public event EventHandler<int>? ConnectionCountChanged;

    /// <summary>Raised when an authenticated client connection opens.</summary>
    public event EventHandler<PipeConnectionEventArgs>? ConnectionOpened;

    /// <summary>Raised when an authenticated client connection closes.</summary>
    public event EventHandler<PipeConnectionEventArgs>? ConnectionClosed;

    /// <summary>Sends a JSON-RPC request to every currently authenticated client connection.</summary>
    /// <param name="method">Method name.</param>
    /// <param name="parameters">Parameters payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of clients that acknowledged the request without error.</returns>
    public async Task<int> SendRequestToAllAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(method))
        {
            throw new ArgumentException("Method name must not be empty.", nameof(method));
        }

        KeyValuePair<long, JsonRpcConnection>[] snapshot = _activeConnections.ToArray();
        if (snapshot.Length == 0)
        {
            return 0;
        }

        int acknowledged = 0;
        for (int i = 0; i < snapshot.Length; i++)
        {
            JsonRpcConnection connection = snapshot[i].Value;
            try
            {
                using var perClientTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                perClientTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                _ = await connection.SendRequestAsync(method, parameters, perClientTimeout.Token).ConfigureAwait(false);
                acknowledged++;
            }
            catch (TransportException)
            {
                // Client disconnected concurrently; continue notifying remaining clients.
            }
            catch (JsonRpcException)
            {
                // Client does not handle this host-initiated method; continue notifying remaining clients.
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Per-client timeout expired; continue notifying remaining clients.
            }
        }

        return acknowledged;
    }

    /// <summary>Accepts and serves connections until cancelled.</summary>
    /// <param name="cancellationToken">Stops the host.</param>
    /// <returns>A task completed when the host stops.</returns>
    /// <remarks>
    /// Two bounded pools of <see cref="PipeHostOptions.MaxConnections"/> each: admissions (a peer accepted, authenticating
    /// or waiting for a slot) and slots (an authenticated connection being served). A peer takes a slot only after it has
    /// authenticated, so an unauthenticated peer can neither hold a slot nor make the host close another connection. When
    /// every slot is taken, the authenticated newcomer closes the connection idle the longest, never one with a call in
    /// flight; when all of them have calls in flight it waits for the first one to free its slot.
    /// </remarks>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        int maxConnections = _options.MaxConnections;
        if (maxConnections < 1 || maxConnections * 2 > MaxPipeInstances)
        {
            throw new InvalidOperationException("MaxConnections must be between 1 and " + (MaxPipeInstances / 2).ToString(CultureInfo.InvariantCulture) + ".");
        }

        using var admissions = new SemaphoreSlim(maxConnections, maxConnections);
        using var slots = new SemaphoreSlim(maxConnections, maxConnections);
        bool firstInstance = true;
        int consecutiveFailures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
                NamedPipeServerStream? created = null;
                try
                {
                    // Up to maxConnections served plus maxConnections admitted: the OS limit is never what refuses a peer.
                    created = PlatformPipes.CreateServer(_options.PipeName, maxConnections * 2, CurrentUserAcl.ForPipe(), firstInstance);
                    firstInstance = false;
                    await created.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A failed accept must never end the loop (a peer that connects and vanishes, a transient pipe error).
                    created?.Dispose();
                    admissions.Release();
                    LogAcceptFailed(_logger, ex.GetType().Name);
                    consecutiveFailures = Math.Min(consecutiveFailures + 1, 10);
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * consecutiveFailures), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                catch
                {
                    created?.Dispose();
                    admissions.Release();
                    throw;
                }

                NamedPipeServerStream pipe = created;
                consecutiveFailures = 0;
                var lease = new SlotLease(admissions, slots);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ServeAsync(pipe, lease, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        lease.ReleaseAll();
                    }
                },
                CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, SlotLease lease, CancellationToken cancellationToken)
    {
        HelloParams? hello = null;
        string? connectionId = null;
        bool counted = false;
        try
        {
            hello = await AuthenticateAsync(pipe, cancellationToken).ConfigureAwait(false);
            if (hello is null)
            {
                return;
            }

            await AcquireSlotAsync(lease, cancellationToken).ConfigureAwait(false);
            counted = true;
            ReportConnections(Interlocked.Increment(ref _connections));
            using var connection = new JsonRpcConnection(pipe, _options.MaxMessageBytes, _handler, _logger, _options.WriteTimeout);
            connectionId = connection.ConnectionId;
            long connectionKey = Interlocked.Increment(ref _nextConnectionKey);
            _activeConnections[connectionKey] = connection;
            ConnectionOpened?.Invoke(this, new PipeConnectionEventArgs(connectionId, SanitizeClientText(hello.ClientName)));
            try
            {
                await connection.RunAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _ = _activeConnections.TryRemove(connectionKey, out _);
            }
        }
        catch (OperationCanceledException)
        {
            pipe.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Pipe closed after a handshake timeout or cancellation.
        }
        catch (TransportException ex)
        {
            LogConnectionRejected(_logger, ex.Message);
            pipe.Dispose();
        }
        catch (IOException ex)
        {
            LogConnectionRejected(_logger, ex.GetType().Name);
            pipe.Dispose();
        }
        catch (JsonException ex)
        {
            LogConnectionRejected(_logger, "malformed message: " + ex.GetType().Name);
            pipe.Dispose();
        }
        finally
        {
            // Authentication failed, the peer vanished, the host stopped while the peer waited for a slot, or the connection
            // ended: never keep the pipe alive once this method leaves (disposing it twice is harmless).
            pipe.Dispose();

            if (hello is not null && counted)
            {
                if (connectionId is not null)
                {
                    ConnectionClosed?.Invoke(this, new PipeConnectionEventArgs(connectionId, SanitizeClientText(hello.ClientName)));
                }

                ReportConnections(Interlocked.Decrement(ref _connections));
            }
        }
    }

    // Takes a slot for an authenticated peer. When all slots are taken: warns once per exhaustion episode, closes the
    // connection idle the longest (never one with a call in flight) and takes its slot; when none is idle, waits.
    private async Task AcquireSlotAsync(SlotLease lease, CancellationToken cancellationToken)
    {
        if (lease.TryTakeSlot())
        {
            Volatile.Write(ref _slotsExhausted, 0);
            return;
        }

        if (Interlocked.Exchange(ref _slotsExhausted, 1) == 0)
        {
            LogSlotsExhausted(_logger, Volatile.Read(ref _connections), _options.MaxConnections);
        }

        while (true)
        {
            TimeSpan wait = TryEvictLongestIdle() ? EvictedSlotWait : SlotPollInterval;
            if (await lease.TakeSlotAsync(wait, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    private bool TryEvictLongestIdle()
    {
        JsonRpcConnection? candidate = null;
        TimeSpan longestIdle = TimeSpan.Zero;
        foreach (KeyValuePair<long, JsonRpcConnection> entry in _activeConnections)
        {
            JsonRpcConnection connection = entry.Value;
            if (connection.Closed.IsCancellationRequested || connection.HasWorkInFlight)
            {
                continue;
            }

            TimeSpan idle = connection.IdleTime;
            if (idle >= _options.MinIdleBeforeEviction && (candidate is null || idle > longestIdle))
            {
                candidate = connection;
                longestIdle = idle;
            }
        }

        // TryCloseIfIdle checks again under the connection's admission lock: a call that arrived since is never cut.
        if (candidate is null || !candidate.TryCloseIfIdle(_options.MinIdleBeforeEviction))
        {
            return false;
        }

        long idleMs = (long)longestIdle.TotalMilliseconds;
        int active = Volatile.Read(ref _connections);
        LogIdleConnectionEvicted(_logger, candidate.ConnectionId, idleMs, active, _options.MaxConnections);
        return true;
    }

    private async Task<HelloParams?> AuthenticateAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using CancellationTokenRegistration onTimeout = timeout.Token.Register(static state => ((Stream)state!).Dispose(), pipe);
        timeout.CancelAfter(_options.HandshakeTimeout);

        try
        {
            JsonRpcMessage request = await Handshake.ReadMessageAsync(pipe, Handshake.MaxHandshakeBytes, timeout.Token).ConfigureAwait(false);

            HelloParams? hello = TryReadHello(request);
            if (hello is null)
            {
                await RejectAsync(pipe, request.Id, JsonRpcErrorCodes.InvalidRequest, "The first message must be " + IpcProtocol.HelloMethod + ".", timeout.Token).ConfigureAwait(false);
                return null;
            }

            if (!SessionTokens.FixedTimeEquals(_options.Token, hello.Token))
            {
                await RejectAsync(pipe, request.Id, JsonRpcErrorCodes.Unauthorized, "Invalid session token.", timeout.Token).ConfigureAwait(false);
                return null;
            }

            if (hello.ProtocolVersion != _options.Hello.ProtocolVersion)
            {
                string message = string.Format(
                    CultureInfo.InvariantCulture,
                    "Protocol version mismatch: host speaks {0}, client speaks {1}. Install matching BIMproxy server and add-in versions.",
                    _options.Hello.ProtocolVersion,
                    hello.ProtocolVersion);
                await RejectAsync(pipe, request.Id, JsonRpcErrorCodes.ProtocolMismatch, message, timeout.Token).ConfigureAwait(false);
                return null;
            }

            JsonElement result = JsonSerializer.SerializeToElement(_options.Hello, ContractsJsonContext.Default.HelloResult);
            await Handshake.WriteMessageAsync(pipe, new JsonRpcMessage { Id = request.Id, Result = result }, Handshake.MaxHandshakeBytes, timeout.Token).ConfigureAwait(false);
            string clientName = SanitizeClientText(hello.ClientName);
            string clientVersion = SanitizeClientText(hello.ClientVersion);
            LogClientAuthenticated(_logger, clientName, clientVersion);
            return hello;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogConnectionRejected(_logger, "handshake timeout");
            return null;
        }
        catch (ObjectDisposedException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogConnectionRejected(_logger, "handshake timeout");
            return null;
        }
        catch (IOException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogConnectionRejected(_logger, "handshake timeout");
            return null;
        }
    }

    private static HelloParams? TryReadHello(JsonRpcMessage request)
    {
        if (!string.Equals(request.Method, IpcProtocol.HelloMethod, StringComparison.Ordinal) || request.Id is null || request.Params is not { } parameters)
        {
            return null;
        }

        try
        {
            return parameters.Deserialize(ContractsJsonContext.Default.HelloParams);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RejectAsync(Stream pipe, long? id, int code, string message, CancellationToken cancellationToken)
    {
        LogConnectionRejected(_logger, message);
        await Handshake.WriteMessageAsync(pipe, new JsonRpcMessage { Id = id, Error = new JsonRpcError(code, message, null) }, Handshake.MaxHandshakeBytes, cancellationToken).ConfigureAwait(false);
    }

    // The client names itself: the text is untrusted. Control characters (line breaks that would forge log lines) become
    // spaces and the length is capped (it ends up in the log and in the activity feed).
    private static string SanitizeClientText(string? text)
    {
        const int MaxLength = 64;
        if (text is null || text.Length == 0)
        {
            return string.Empty;
        }

        string value = text;

        int length = Math.Min(value.Length, MaxLength);
        if (length < value.Length && char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }

        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = char.IsControl(value[i]) ? ' ' : value[i];
        }

        return new string(chars);
    }

    private void ReportConnections(int count) => ConnectionCountChanged?.Invoke(this, count);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning, Message = "IPC connection rejected: {Reason}")]
    private static partial void LogConnectionRejected(ILogger logger, string reason);

    [LoggerMessage(EventId = 1103, Level = LogLevel.Warning, Message = "IPC accept failed, retrying: {Reason}")]
    private static partial void LogAcceptFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Information, Message = "IPC client authenticated: {ClientName} {ClientVersion}")]
    private static partial void LogClientAuthenticated(ILogger logger, string clientName, string clientVersion);

    [LoggerMessage(EventId = 1104, Level = LogLevel.Warning, Message = "IPC connection slots exhausted: {Active} of {Max} in use; a new client takes the slot of the connection idle the longest, or waits while every connection has a call in flight.")]
    private static partial void LogSlotsExhausted(ILogger logger, int active, int max);

    [LoggerMessage(EventId = 1105, Level = LogLevel.Information, Message = "IPC connection {ConnectionId} closed after {IdleMs} ms idle to make room for a new client ({Active} of {Max} in use).")]
    private static partial void LogIdleConnectionEvicted(ILogger logger, string connectionId, long idleMs, int active, int max);

    // The admission and the slot one accepted peer holds; each is released exactly once.
    private sealed class SlotLease
    {
        private readonly SemaphoreSlim _admissions;
        private readonly SemaphoreSlim _slots;
        private int _admissionHeld = 1;
        private int _slotHeld;

        public SlotLease(SemaphoreSlim admissions, SemaphoreSlim slots)
        {
            _admissions = admissions;
            _slots = slots;
        }

        public bool TryTakeSlot()
        {
            if (!_slots.Wait(0))
            {
                return false;
            }

            OnSlotTaken();
            return true;
        }

        public async Task<bool> TakeSlotAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (!await _slots.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            OnSlotTaken();
            return true;
        }

        public void ReleaseAll()
        {
            ReleaseAdmission();
            if (Interlocked.Exchange(ref _slotHeld, 0) == 1)
            {
                Release(_slots);
            }
        }

        private static void Release(SemaphoreSlim semaphore)
        {
            try
            {
                semaphore.Release();
            }
            catch (ObjectDisposedException)
            {
                // Host already stopped and disposed the semaphore.
            }
        }

        // Served from now on: the admission goes back so that the next peer can be accepted.
        private void OnSlotTaken()
        {
            Volatile.Write(ref _slotHeld, 1);
            ReleaseAdmission();
        }

        private void ReleaseAdmission()
        {
            if (Interlocked.Exchange(ref _admissionHeld, 0) == 1)
            {
                Release(_admissions);
            }
        }
    }
}

/// <summary>Event payload describing an authenticated IPC client connection opening or closing.</summary>
public sealed class PipeConnectionEventArgs : EventArgs
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="connectionId">Unique connection identifier.</param>
    /// <param name="clientName">Authenticated client name from the hello handshake.</param>
    public PipeConnectionEventArgs(string connectionId, string clientName)
    {
        ConnectionId = connectionId ?? throw new ArgumentNullException(nameof(connectionId));
        ClientName = clientName ?? string.Empty;
    }

    /// <summary>Gets the unique identifier of the IPC connection.</summary>
    public string ConnectionId { get; }

    /// <summary>Gets the authenticated client name (e.g. <c>BIMproxy.Server</c>).</summary>
    public string ClientName { get; }
}
