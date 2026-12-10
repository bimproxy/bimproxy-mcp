// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Framing;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Transport.Rpc;

/// <summary>
/// Bidirectional JSON-RPC 2.0 over a framed stream: correlates responses, dispatches requests concurrently,
/// propagates cancellation (<c>$/cancelRequest</c>) and fails pending calls when the connection closes.
/// </summary>
public sealed partial class JsonRpcConnection : IJsonRpcNotificationSender, IDisposable
{
    /// <summary>Maximum number of requests a peer may have in flight on one connection.</summary>
    public const int MaxConcurrentIncomingRequests = 32;

    /// <summary>Maximum number of protocol errors (parse errors) allowed on one connection before closing it.</summary>
    public const int MaxProtocolErrors = 8;

    /// <summary>Default maximum time a single outgoing frame write may block before the connection is closed.</summary>
    public static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(5);

    private const int MaxPendingOutgoingWrites = 128;

    private readonly Stream _stream;
    private readonly int _maxMessageBytes;
    private readonly IJsonRpcRequestHandler? _handler;
    private readonly ILogger _logger;
    private readonly TimeSpan _writeTimeout;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _incoming = new();
    private readonly ConcurrentQueue<OutgoingWrite> _outgoing = new();
    private readonly SemaphoreSlim _outgoingSignal = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly object _writerStartLock = new();

    // Serializes "admit a new call" against "close because idle": a call admitted under this lock is never evicted.
    private readonly object _admissionLock = new();
    private Task? _writerTask;
    private long _nextId;
    private int _pendingOutgoingCount;
    private int _unflushedWrites;
    private long _lastActivityTimestamp = Stopwatch.GetTimestamp();
    private bool _evicted;
    private int _writeTimedOut;
    private int _streamClosed;
    private int _disposed;

    /// <summary>Initializes a new instance with <see cref="DefaultWriteTimeout"/>. Call <see cref="RunAsync"/> to start reading.</summary>
    /// <param name="stream">An authenticated, connected stream. Owned by the connection.</param>
    /// <param name="maxMessageBytes">Maximum message size in both directions.</param>
    /// <param name="handler">Handler of incoming requests; null for a pure client.</param>
    /// <param name="logger">Logger.</param>
    public JsonRpcConnection(Stream stream, int maxMessageBytes, IJsonRpcRequestHandler? handler, ILogger logger)
        : this(stream, maxMessageBytes, handler, logger, DefaultWriteTimeout)
    {
    }

    /// <summary>Initializes a new instance. Call <see cref="RunAsync"/> to start reading.</summary>
    /// <param name="stream">An authenticated, connected stream. Owned by the connection.</param>
    /// <param name="maxMessageBytes">Maximum message size in both directions.</param>
    /// <param name="handler">Handler of incoming requests; null for a pure client.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="writeTimeout">Maximum time a single outgoing write may block before the connection is closed.</param>
    public JsonRpcConnection(Stream stream, int maxMessageBytes, IJsonRpcRequestHandler? handler, ILogger logger, TimeSpan writeTimeout)
    {
        if (writeTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(writeTimeout), "Write timeout must be positive.");
        }

        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _maxMessageBytes = maxMessageBytes;
        _handler = handler;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _writeTimeout = writeTimeout;
        _lifetimeToken = _lifetime.Token;
    }

    /// <summary>Gets the unique identifier of this authenticated IPC connection.</summary>
    public string ConnectionId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets a token cancelled when the connection closes.</summary>
    public CancellationToken Closed => _lifetimeToken;

    /// <summary>
    /// Gets a value indicating whether the connection has work in flight: a request from the peer being handled, a request
    /// to the peer awaiting its response, or a frame not yet written. Such a connection is never closed as idle.
    /// </summary>
    /// <remarks>
    /// The order of the checks matters: a handled request queues its response before it leaves <c>_incoming</c>, so reading
    /// <c>_incoming</c> first and the write counter last never misses a request that is between the two.
    /// </remarks>
    internal bool HasWorkInFlight => !_incoming.IsEmpty || !_pending.IsEmpty || Volatile.Read(ref _unflushedWrites) > 0;

    /// <summary>Gets the time since the last frame was read or written, or the last call completed.</summary>
    internal TimeSpan IdleTime
    {
        get
        {
            long elapsed = Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastActivityTimestamp);
            return TimeSpan.FromSeconds(Math.Max(0, elapsed) / (double)Stopwatch.Frequency);
        }
    }

    /// <summary>
    /// Closes the connection if it has no work in flight and has been idle at least <paramref name="minimumIdle"/>.
    /// Atomic with the admission of new calls: once this returns true, no call was or will be accepted on this connection.
    /// </summary>
    /// <param name="minimumIdle">Minimum idle time.</param>
    /// <returns>True when the connection was closed by this call.</returns>
    internal bool TryCloseIfIdle(TimeSpan minimumIdle)
    {
        lock (_admissionLock)
        {
            if (_evicted || _lifetimeToken.IsCancellationRequested || HasWorkInFlight || IdleTime < minimumIdle)
            {
                return false;
            }

            _evicted = true;
        }

        CloseAndAbortStream();
        return true;
    }

    /// <summary>Raised when a one-way JSON-RPC notification (other than <c>$/cancelRequest</c>) arrives from the peer.</summary>
    public event EventHandler<JsonRpcNotificationEventArgs>? NotificationReceived;

    /// <inheritdoc />
    public void TrySendNotification(string method, JsonElement parameters)
    {
        if (string.IsNullOrEmpty(method) || _lifetimeToken.IsCancellationRequested)
        {
            return;
        }

        EnqueueWrite(new JsonRpcMessage { Method = method, Params = parameters }, null);
    }

    /// <summary>Reads and dispatches messages until the peer disconnects or a protocol violation occurs.</summary>
    /// <param name="cancellationToken">Stops reading and closes the connection.</param>
    /// <returns>A task completed when the connection is closed.</returns>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        EnsureWriterStarted();
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        int protocolErrors = 0;
        try
        {
            while (!linked.IsCancellationRequested)
            {
                JsonRpcMessage? message;
                using (RentedFrame? frame = await FrameCodec.ReadAsync(_stream, _maxMessageBytes, linked.Token).ConfigureAwait(false))
                {
                    if (frame is null)
                    {
                        break;
                    }

                    message = TryParse(frame);
                }

                if (message is null)
                {
                    protocolErrors++;
                    if (protocolErrors >= MaxProtocolErrors)
                    {
                        LogProtocolViolation(_logger, string.Format(CultureInfo.InvariantCulture, "Protocol error limit ({0}) reached.", MaxProtocolErrors));
                        break;
                    }

                    // Never await writes on the read loop: queue through the serialized writer so a non-reading peer cannot deadlock reading.
                    EnqueueError(null, JsonRpcErrorCodes.ParseError, "Invalid JSON-RPC message.", null);
                    continue;
                }

                Dispatch(message);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Normal shutdown or connection closed after a write timeout.
        }
        catch (ObjectDisposedException) when (_lifetimeToken.IsCancellationRequested)
        {
            // Stream closed while reading (for example after a write timeout or Dispose).
        }
        catch (TransportException ex)
        {
            LogProtocolViolation(_logger, ex.Message);
        }
        catch (IOException ex)
        {
            if (!_lifetimeToken.IsCancellationRequested)
            {
                LogConnectionLost(_logger, ex.Message);
            }
        }
        finally
        {
            Close();
            Task? writer = Volatile.Read(ref _writerTask);
            if (writer is not null)
            {
                await writer.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Sends a request and waits for its response.</summary>
    /// <param name="method">Method name.</param>
    /// <param name="parameters">Parameters.</param>
    /// <param name="cancellationToken">Cancels the request; the peer is notified.</param>
    /// <returns>The JSON result.</returns>
    /// <exception cref="JsonRpcException">When the peer returns an error.</exception>
    /// <exception cref="TransportException">When the connection closes before the response.</exception>
    public async Task<JsonElement> SendRequestAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        long id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool evicted;
        lock (_admissionLock)
        {
            evicted = _evicted;
            if (!evicted)
            {
                _pending[id] = completion;
            }
        }

        if (evicted)
        {
            throw new TransportException("The connection is closed.");
        }

        if (_lifetimeToken.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            throw new TransportException("The connection is closed.");
        }

        try
        {
            await WriteAsync(new JsonRpcMessage { Id = id, Method = method, Params = parameters }).ConfigureAwait(false);
            using (cancellationToken.Register(static state => ((TaskCompletionSource<JsonElement>)state!).TrySetCanceled(), completion))
            {
                return await completion.Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TrySendCancelAsync(id).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        CloseAndAbortStream();
        DrainOutgoingAsClosed();
        _outgoingSignal.Dispose();
        _lifetime.Dispose();
    }

    private static JsonRpcMessage? TryParse(RentedFrame frame)
    {
        try
        {
            JsonRpcMessage? message = JsonSerializer.Deserialize(frame.Span, ContractsJsonContext.Default.JsonRpcMessage);
            return message is not null && string.Equals(message.Jsonrpc, "2.0", StringComparison.Ordinal) ? message : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void TouchActivity() => Interlocked.Exchange(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());

    private void Dispatch(JsonRpcMessage message)
    {
        TouchActivity();
        if (message.Method is null)
        {
            CompletePending(message);
            return;
        }

        if (string.Equals(message.Method, IpcProtocol.CancelMethod, StringComparison.Ordinal))
        {
            CancelIncoming(message);
            return;
        }

        if (message.Id is not long id)
        {
            RaiseNotification(message.Method, message.Params);
            return;
        }

        if (_handler is null)
        {
            EnqueueError(id, JsonRpcErrorCodes.MethodNotFound, "This endpoint does not accept requests.", null);
            return;
        }

        if (_incoming.Count >= MaxConcurrentIncomingRequests)
        {
            EnqueueError(id, JsonRpcErrorCodes.InvalidRequest, "Too many concurrent requests.", null);
            return;
        }

        CancellationTokenSource requestCancellation;
        try
        {
            requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        }
        catch (ObjectDisposedException)
        {
            // Connection disposed concurrently.
            return;
        }

        bool added;
        lock (_admissionLock)
        {
            if (_evicted)
            {
                // Closed as idle just before this frame was read: the call is never started.
                requestCancellation.Dispose();
                return;
            }

            added = _incoming.TryAdd(id, requestCancellation);
        }

        if (!added)
        {
            requestCancellation.Dispose();
            EnqueueError(id, JsonRpcErrorCodes.InvalidRequest, "Duplicate request id.", null);
            return;
        }

        _ = Task.Run(() => HandleIncomingAsync(id, message.Method, message.Params, requestCancellation));
    }

    private async Task HandleIncomingAsync(long id, string method, JsonElement? parameters, CancellationTokenSource requestCancellation)
    {
        try
        {
            JsonElement result = _handler is IJsonRpcContextualRequestHandler contextual
                ? await contextual.HandleAsync(method, parameters, this, requestCancellation.Token).ConfigureAwait(false)
                : await _handler!.HandleAsync(method, parameters, requestCancellation.Token).ConfigureAwait(false);
            EnqueueWrite(new JsonRpcMessage { Id = id, Result = result }, null);
        }
        catch (JsonRpcException ex)
        {
            EnqueueError(id, ex.Code, ex.Message, ex.BimproxyCode);
        }
        catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
        {
            if (!_lifetimeToken.IsCancellationRequested)
            {
                EnqueueError(id, JsonRpcErrorCodes.RequestCancelled, "Request cancelled.", null);
            }
        }
#pragma warning disable CA1031 // A handler bug must not kill the connection: it is logged and reported as an internal error.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogHandlerFailure(_logger, ex, method);
            EnqueueError(id, JsonRpcErrorCodes.InternalError, "Internal error.", null);
        }
        finally
        {
            TouchActivity();
            _incoming.TryRemove(id, out _);
            requestCancellation.Dispose();
        }
    }

    private void RaiseNotification(string method, JsonElement? parameters)
    {
        EventHandler<JsonRpcNotificationEventArgs>? handler = NotificationReceived;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, new JsonRpcNotificationEventArgs(method, parameters));
        }
#pragma warning disable CA1031 // A notification observer bug must not kill the IPC read loop.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogHandlerFailure(_logger, ex, method);
        }
    }

    private void CompletePending(JsonRpcMessage message)
    {
        if (message.Id is not long id || !_pending.TryRemove(id, out TaskCompletionSource<JsonElement>? completion))
        {
            return;
        }

        if (message.Error is { } error)
        {
            completion.TrySetException(new JsonRpcException(error.Code, error.Message, error.BimproxyCode));
        }
        else if (message.Result is { } result)
        {
            completion.TrySetResult(result);
        }
        else
        {
            completion.TrySetException(new JsonRpcException(JsonRpcErrorCodes.InvalidRequest, "Response without result or error."));
        }
    }

    private void CancelIncoming(JsonRpcMessage message)
    {
        if (message.Params is not { } parameters)
        {
            return;
        }

        try
        {
            CancelParams? cancel = parameters.Deserialize(ContractsJsonContext.Default.CancelParams);
            if (cancel is not null && _incoming.TryGetValue(cancel.Id, out CancellationTokenSource? source))
            {
                source.Cancel();
            }
        }
        catch (JsonException)
        {
            // A malformed cancellation is ignored: there is nothing to cancel.
        }
        catch (ObjectDisposedException)
        {
            // The request completed concurrently.
        }
    }

    private async Task TrySendCancelAsync(long id)
    {
        try
        {
            JsonElement parameters = JsonSerializer.SerializeToElement(new CancelParams(id), ContractsJsonContext.Default.CancelParams);
            await WriteAsync(new JsonRpcMessage { Method = IpcProtocol.CancelMethod, Params = parameters }).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Connection already gone: nothing left to cancel.
        }
        catch (ObjectDisposedException)
        {
            // Connection already disposed: nothing left to cancel.
        }
    }

    private void EnqueueError(long? id, int code, string message, string? bimproxyCode) =>
        EnqueueWrite(new JsonRpcMessage { Id = id, Error = new JsonRpcError(code, message, bimproxyCode) }, null);

    private Task<bool> WriteAsync(JsonRpcMessage message)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueWrite(message, completion);
        return completion.Task;
    }

    private void EnqueueWrite(JsonRpcMessage message, TaskCompletionSource<bool>? completion)
    {
        if (_lifetimeToken.IsCancellationRequested)
        {
            completion?.TrySetException(new TransportException("The connection is closed."));
            return;
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, ContractsJsonContext.Default.JsonRpcMessage);
        if (payload.Length == 0 || payload.Length > _maxMessageBytes)
        {
            if (completion is null && message.Id is long responseId && message.Method is null)
            {
                LogResponseTooLarge(_logger, payload.Length, _maxMessageBytes);
                var limitError = new JsonRpcMessage
                {
                    Id = responseId,
                    Error = new JsonRpcError(JsonRpcErrorCodes.InternalError, "The response is too large.", ErrorCodes.LimitExceeded),
                };
                byte[] fallback = JsonSerializer.SerializeToUtf8Bytes(limitError, ContractsJsonContext.Default.JsonRpcMessage);
                if (fallback.Length > 0 && fallback.Length <= _maxMessageBytes)
                {
                    payload = fallback;
                }
                else
                {
                    LogProtocolViolation(_logger, string.Format(CultureInfo.InvariantCulture, "Outgoing message size {0} is outside 1..{1} bytes.", payload.Length, _maxMessageBytes));
                    return;
                }
            }
            else
            {
                var ex = new TransportException(string.Format(CultureInfo.InvariantCulture, "Outgoing message size {0} is outside 1..{1} bytes.", payload.Length, _maxMessageBytes));
                if (completion is not null)
                {
                    completion.TrySetException(ex);
                }
                else
                {
                    LogProtocolViolation(_logger, ex.Message);
                }

                return;
            }
        }

        int pendingCount = Interlocked.Increment(ref _pendingOutgoingCount);
        if (pendingCount > MaxPendingOutgoingWrites)
        {
            Interlocked.Decrement(ref _pendingOutgoingCount);
            LogWriteQueueOverflow(_logger, MaxPendingOutgoingWrites);
            CloseAndAbortStream();
            completion?.TrySetException(new TransportException("The connection outgoing queue is full."));
            return;
        }

        EnsureWriterStarted();
        Interlocked.Increment(ref _unflushedWrites);
        _outgoing.Enqueue(new OutgoingWrite(payload, completion));
        if (_lifetimeToken.IsCancellationRequested)
        {
            DrainOutgoingAsClosed();
            return;
        }

        try
        {
            _outgoingSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Connection disposed concurrently while queueing a write.
            DrainOutgoingAsClosed();
        }
    }

    private void EnsureWriterStarted()
    {
        if (Volatile.Read(ref _writerTask) is not null)
        {
            return;
        }

        lock (_writerStartLock)
        {
            if (_writerTask is null && !_lifetimeToken.IsCancellationRequested)
            {
                _writerTask = Task.Run(RunWriterAsync);
            }
        }
    }

    private async Task RunWriterAsync()
    {
        try
        {
            while (!_lifetimeToken.IsCancellationRequested)
            {
                await _outgoingSignal.WaitAsync(_lifetimeToken).ConfigureAwait(false);
                if (!_outgoing.TryDequeue(out OutgoingWrite item))
                {
                    continue;
                }

                Interlocked.Decrement(ref _pendingOutgoingCount);
                try
                {
                    await WriteOneFrameAsync(item).ConfigureAwait(false);
                }
                finally
                {
                    TouchActivity();
                    Interlocked.Decrement(ref _unflushedWrites);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            // Normal shutdown or write timeout already handled.
        }
        catch (ObjectDisposedException) when (_lifetimeToken.IsCancellationRequested || Volatile.Read(ref _disposed) == 1)
        {
            // Connection disposed while waiting for outgoing frames.
        }
        finally
        {
            DrainOutgoingAsClosed();
        }
    }

    private async Task WriteOneFrameAsync(OutgoingWrite item)
    {
        using var writeTimeout = new CancellationTokenSource(_writeTimeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, writeTimeout.Token);
        using CancellationTokenRegistration onTimeout = writeTimeout.Token.Register(static state => ((JsonRpcConnection)state!).AbortOnWriteTimeout(), this);
        try
        {
            await FrameCodec.WriteAsync(_stream, new ArraySegment<byte>(item.Payload), _maxMessageBytes, linked.Token).ConfigureAwait(false);
            item.Completion?.TrySetResult(true);
        }
        catch (OperationCanceledException ex) when (writeTimeout.IsCancellationRequested)
        {
            AbortOnWriteTimeout();
            item.Completion?.TrySetException(new TransportException("Timed out writing to the IPC connection.", ex));
        }
        catch (OperationCanceledException ex) when (_lifetimeToken.IsCancellationRequested)
        {
            item.Completion?.TrySetException(new TransportException("The connection is closed.", ex));
        }
        catch (TransportException ex)
        {
            item.Completion?.TrySetException(ex);
        }
        catch (IOException ex)
        {
            if (!writeTimeout.IsCancellationRequested)
            {
                LogConnectionLost(_logger, ex.Message);
                Close();
            }

            item.Completion?.TrySetException(new TransportException("The connection was lost while writing.", ex));
        }
        catch (ObjectDisposedException ex)
        {
            if (!writeTimeout.IsCancellationRequested && !_lifetimeToken.IsCancellationRequested)
            {
                Close();
            }

            item.Completion?.TrySetException(new TransportException("The connection is closed.", ex));
        }
    }

    private void AbortOnWriteTimeout()
    {
        if (Interlocked.Exchange(ref _writeTimedOut, 1) == 0 && !_lifetimeToken.IsCancellationRequested)
        {
            LogWriteTimeout(_logger, (int)_writeTimeout.TotalMilliseconds);
        }

        CloseAndAbortStream();
    }

    private void CloseAndAbortStream()
    {
        Close();
        CloseStreamOnce();
    }

    private void CloseStreamOnce()
    {
        if (Interlocked.Exchange(ref _streamClosed, 1) == 0)
        {
            _stream.Dispose();
        }
    }

    private void DrainOutgoingAsClosed()
    {
        while (_outgoing.TryDequeue(out OutgoingWrite item))
        {
            Interlocked.Decrement(ref _pendingOutgoingCount);
            Interlocked.Decrement(ref _unflushedWrites);
            item.Completion?.TrySetException(new TransportException("The connection is closed."));
        }
    }

    private void Close()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Connection already disposed.
        }

        foreach (long id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out TaskCompletionSource<JsonElement>? completion))
            {
                completion.TrySetException(new TransportException("The connection was closed before the response arrived."));
            }
        }
    }

    [LoggerMessage(EventId = 1001, Level = LogLevel.Warning, Message = "IPC protocol violation, closing the connection: {Reason}")]
    private static partial void LogProtocolViolation(ILogger logger, string reason);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Information, Message = "IPC connection lost: {Reason}")]
    private static partial void LogConnectionLost(ILogger logger, string reason);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Error, Message = "Unhandled failure in IPC handler for {Method}")]
    private static partial void LogHandlerFailure(ILogger logger, Exception exception, string method);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning, Message = "IPC write timed out after {TimeoutMs} ms, closing the connection.")]
    private static partial void LogWriteTimeout(ILogger logger, int timeoutMs);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Warning, Message = "IPC outgoing write queue exceeded {Limit} pending frames, closing the connection.")]
    private static partial void LogWriteQueueOverflow(ILogger logger, int limit);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Warning, Message = "IPC response size {Size} bytes exceeds limit {Limit} bytes; returning limit_exceeded.")]
    private static partial void LogResponseTooLarge(ILogger logger, int size, int limit);

    private readonly struct OutgoingWrite
    {
        public OutgoingWrite(byte[] payload, TaskCompletionSource<bool>? completion)
        {
            Payload = payload;
            Completion = completion;
        }

        public byte[] Payload { get; }

        public TaskCompletionSource<bool>? Completion { get; }
    }
}
