// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Transport;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Server.Revit;

/// <summary>
/// Connection from the MCP server to one Revit instance. Discovers instances through the session store,
/// connects lazily, reconnects after a lost connection, and maps every failure to a structured tool error.
/// </summary>
internal sealed partial class RevitGateway : IDisposable
{
    /// <summary>Environment variable selecting the Revit process id when several instances are running.</summary>
    public const string TargetProcessVariable = "BIMPROXY_REVIT_PID";

    /// <summary>Code of the warning added when the server picked the only Revit instance with an open document.</summary>
    public const string AutoSelectedWarningCode = "revit_instance_auto_selected";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    // Probes run in parallel; 2 s leaves room for a loaded PC without making a dead session slow to skip.
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CircuitNotifyTimeout = TimeSpan.FromSeconds(1);

    // Room kept for the JSON-RPC envelope around the call parameters when checking the size of a message before sending it.
    private const int MessageEnvelopeMargin = 4096;

    private readonly SessionStore _sessions;
    private readonly BimproxyLimits _limits;
    private readonly ILogger<RevitGateway> _logger;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly string _clientVersion = typeof(RevitGateway).Assembly.GetName().Version?.ToString() ?? "0.0.0";
    private readonly EgressFilter _egress;
    private readonly IJsonRpcRequestHandler? _incomingHandler;
    private readonly ConcurrentDictionary<string, Action<int, int>> _progressHandlers = new(StringComparer.Ordinal);
    private ClientSession? _session;
    // Process id of an instance chosen by document state, until the warning has been added to a response (0 = none).
    private int _autoSelectedProcessId;

    public RevitGateway(
        SessionStore sessions,
        BimproxyLimits limits,
        EgressFilter egress,
        ILogger<RevitGateway> logger,
        IJsonRpcRequestHandler? incomingHandler = null)
    {
        _egress = egress;
        _sessions = sessions;
        _limits = limits;
        _logger = logger;
        _incomingHandler = incomingHandler;
    }

    /// <summary>
    /// Best-effort notification to the Revit add-in window when the circuit breaker opens or closes.
    /// Never throws or delays callers when Revit is absent or does not implement the method.
    /// </summary>
    public async Task NotifyCircuitStateAsync(CircuitBreakerStateNotification notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ClientSession? session = Volatile.Read(ref _session);
        if (session is not { IsConnected: true })
        {
            if (_sessions.ListLive().Count == 0)
            {
                return;
            }

            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(CircuitNotifyTimeout);
                session = await GetSessionAsync(connectCts.Token).ConfigureAwait(false);
            }
            catch (BimproxyException)
            {
                // Revit unavailable or ambiguous: UI notification is best-effort only.
                return;
            }
            catch (TransportException)
            {
                // Pipe dropped while connecting: UI notification is best-effort only.
                return;
            }
            catch (JsonRpcException)
            {
                // Handshake refused: UI notification is best-effort only, circuit_open must still be returned.
                return;
            }
            catch (ObjectDisposedException)
            {
                // Gateway disposed while the server shuts down: nothing to notify.
                return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Short notification timeout expired: do not stall the MCP response.
                return;
            }
        }

        try
        {
            using var notifyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            notifyCts.CancelAfter(CircuitNotifyTimeout);
            JsonElement parameters = JsonSerializer.SerializeToElement(
                notification,
                CircuitBreakerJsonContext.Default.CircuitBreakerStateNotification);
            _ = await session.Connection.SendRequestAsync(CircuitBreakerProtocol.StateMethod, parameters, notifyCts.Token).ConfigureAwait(false);
        }
        catch (TransportException)
        {
            // Connection dropped while reporting circuit state: best-effort UI notification only.
        }
        catch (JsonRpcException)
        {
            // Host does not implement bimproxy/circuit/state (e.g. test double): ignore cleanly.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Short notification timeout expired: do not delay returning circuit_open to the AI.
        }
    }

    /// <summary>
    /// Sends an approval card request to the Revit BIMproxy window over the shared IPC channel.
    /// Does not enter Revit's main-thread queue.
    /// </summary>
    public async Task<bool> RequestApprovalAsync(ApprovalRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ClientSession session;
        try
        {
            session = await GetSessionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (BimproxyException)
        {
            return false;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ConnectTimeout);
            JsonElement parameters = JsonSerializer.SerializeToElement(
                request,
                ApprovalJsonContext.Default.ApprovalRequestMessage);
            JsonElement response = await session.Connection.SendRequestAsync(
                ApprovalProtocol.RequestMethod,
                parameters,
                timeoutCts.Token).ConfigureAwait(false);
            ApprovalAck? ack = response.Deserialize(ApprovalJsonContext.Default.ApprovalAck);
            return ack?.Received == true;
        }
        catch (TransportException)
        {
            return false;
        }
        catch (JsonRpcException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Best-effort dismissal of a pending approval card in Revit when the wait times out or is cancelled.</summary>
    public async Task CancelApprovalAsync(string approvalId, string reason, CancellationToken cancellationToken)
    {
        ClientSession? session = Volatile.Read(ref _session);
        if (session is not { IsConnected: true })
        {
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(CircuitNotifyTimeout);
            JsonElement parameters = JsonSerializer.SerializeToElement(
                new ApprovalCancelMessage(approvalId, reason),
                ApprovalJsonContext.Default.ApprovalCancelMessage);
            _ = await session.Connection.SendRequestAsync(ApprovalProtocol.CancelMethod, parameters, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (TransportException)
        {
            // Best-effort UI cleanup only.
        }
        catch (JsonRpcException)
        {
            // Host does not implement bimproxy/approval/cancel: ignore cleanly.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Best-effort UI cleanup timeout expired.
        }
    }

    /// <summary>
    /// Returns the session of the Revit this server talks to (the same choice as a tool call): its process, its Revit year and its token.
    /// Expert mode needs it to find the Revit installation to compile against, and to seal the compiled script for the add-in.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The session.</returns>
    public async Task<SessionInfo> GetTargetSessionAsync(CancellationToken cancellationToken)
    {
        ClientSession session = await GetSessionAsync(cancellationToken).ConfigureAwait(false);
        return session.Session;
    }

    public async Task<ToolCallResult> CallToolAsync(
        string tool,
        JsonElement arguments,
        string callId,
        string? clientName,
        CancellationToken cancellationToken,
        Action<int, int>? onProgress = null,
        bool isInternal = false,
        BIMproxy.Server.Tools.ChainCallInfo? chain = null)
    {
        ClientSession session;
        try
        {
            session = await GetSessionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (BimproxyException ex)
        {
            return _egress.Failure(ex, callId);
        }

        if (onProgress is not null)
        {
            _progressHandlers[callId] = onProgress;
        }

        JsonElement parameters;
        try
        {
            parameters = JsonSerializer.SerializeToElement(new ToolCallParams(tool, arguments, callId, clientName, isInternal, chain?.ChainId, chain?.Step, chain?.Definition), ContractsJsonContext.Default.ToolCallParams);
        }
        catch (JsonException ex)
        {
            // The arguments cannot be encoded (too deeply nested or too large for the contract): the AI must change them.
            if (onProgress is not null)
            {
                _ = _progressHandlers.TryRemove(callId, out _);
            }

            LogInvalidArguments(_logger, ex);
            return _egress.Failure(
                new BimproxyException(ErrorCodes.InvalidArguments, "The arguments cannot be sent to Revit.", "Simplify the arguments: avoid deep nesting and very large values."),
                callId);
        }

        if (Encoding.UTF8.GetByteCount(parameters.GetRawText()) > _limits.MaxMessageBytes - MessageEnvelopeMargin)
        {
            // Refused here: sending it would make the transport drop a healthy connection.
            if (onProgress is not null)
            {
                _ = _progressHandlers.TryRemove(callId, out _);
            }

            return _egress.Failure(
                new BimproxyException(
                    ErrorCodes.LimitExceeded,
                    "The arguments are too large to send to Revit.",
                    "Split the request: send fewer elements, ids or values per call (a few hundred is usually enough), or several calls."),
                callId);
        }

        try
        {
            JsonElement result = await session.Connection.SendRequestAsync(IpcProtocol.ToolsCallMethod, parameters, cancellationToken).ConfigureAwait(false);
            return result.Deserialize(ContractsJsonContext.Default.ToolCallResult)
                ?? throw new JsonException("Empty tool result from the add-in.");
        }
        catch (TransportException ex)
        {
            LogConnectionLost(_logger, ex.Message);
            await ResetAsync(session).ConfigureAwait(false);
            return _egress.Failure(
                new BimproxyException(ErrorCodes.RevitUnavailable, "The connection to Revit was lost during the call.", "Check that Revit is still open, then retry once. If the call modified the model, read it again before retrying."),
                callId);
        }
        catch (JsonRpcException ex) when (ex.Code == JsonRpcErrorCodes.RequestCancelled)
        {
            return _egress.Failure(new BimproxyException(ErrorCodes.Cancelled, "The call was cancelled."), callId);
        }
        catch (JsonRpcException ex)
        {
            LogRpcError(_logger, ex.Code, ex.Message);
            return _egress.Failure(MapRpcError(ex), callId);
        }
        catch (JsonException ex)
        {
            LogInvalidResult(_logger, ex);
            return _egress.InternalError(callId);
        }
        finally
        {
            if (onProgress is not null)
            {
                _ = _progressHandlers.TryRemove(callId, out _);
            }
        }
    }

    /// <summary>Maps a JSON-RPC error of the add-in to a structured error with a code and an actionable hint.</summary>
    /// <param name="error">The error returned by the add-in.</param>
    /// <returns>The BIMproxy error to give to the AI (the add-in message is never forwarded).</returns>
    internal static BimproxyException MapRpcError(JsonRpcException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        string? code = error.BimproxyCode;
        if (string.Equals(code, ErrorCodes.RevitBusy, StringComparison.Ordinal)
            || (code is null && error.Code == JsonRpcErrorCodes.InvalidRequest
                && error.Message.Contains("Too many concurrent", StringComparison.Ordinal)))
        {
            return new BimproxyException(
                ErrorCodes.RevitBusy,
                "Revit is busy with other requests.",
                "Wait a few seconds, then retry once. Send fewer calls at the same time.");
        }

        if (string.Equals(code, ErrorCodes.LimitExceeded, StringComparison.Ordinal))
        {
            return new BimproxyException(
                ErrorCodes.LimitExceeded,
                "The request or the response exceeds a limit of the add-in.",
                "Use a smaller 'limit', fewer ids or a narrower filter, and page through the rest.");
        }

        if (error.Code is JsonRpcErrorCodes.Unauthorized or JsonRpcErrorCodes.ProtocolMismatch)
        {
            return new BimproxyException(
                ErrorCodes.RevitUnavailable,
                "The BIMproxy add-in refused the connection.",
                "Restart Revit and the AI client so that both use the same BIMproxy version, then retry.");
        }

        if (error.Code == JsonRpcErrorCodes.InvalidParams)
        {
            return new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The add-in could not read the arguments.",
                "Check the arguments against the schema from describe_tool, then retry.");
        }

        return new BimproxyException(code ?? ErrorCodes.InternalError, "The BIMproxy add-in rejected the call.", null);
    }

    public void Dispose()
    {
        if (_session is not null)
        {
            _session.Connection.NotificationReceived -= OnConnectionNotification;
            _session.Dispose();
        }

        _connectLock.Dispose();
    }

    /// <summary>Lists the reachable Revit instances: process alive and handshake succeeded.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The instances ordered by process id; the one this server talks to (or would talk to) is flagged connected.</returns>
    public async Task<IReadOnlyList<RevitInstanceInfo>> ListInstancesAsync(CancellationToken cancellationToken)
    {
        List<SessionInfo> candidates = _sessions.ListLive()
            .Where(s => string.Equals(s.HostKind, "revit", StringComparison.Ordinal) && s.ProtocolVersion == IpcProtocol.Version)
            .ToList();

        if (candidates.Count == 0)
        {
            return [];
        }

        ClientSession? active = Volatile.Read(ref _session);
        string? activeInstanceId = active is { IsConnected: true } ? active.Session.InstanceId : null;

        Task<(SessionInfo Session, string RevitVersion)?>[] probes = candidates
            .Select(session => ProbeAsync(session, active, activeInstanceId, cancellationToken))
            .ToArray();

        (SessionInfo Session, string RevitVersion)?[] results = await Task.WhenAll(probes).ConfigureAwait(false);
        List<(SessionInfo Session, string RevitVersion)> reachable = results
            .Where(r => r.HasValue)
            .Select(r => r!.Value)
            .OrderBy(r => r.Session.ProcessId)
            .ThenBy(r => r.Session.InstanceId, StringComparer.Ordinal)
            .ToList();

        string? currentInstanceId = FindCurrentInstanceId(reachable, activeInstanceId);
        return reachable
            .Select(r => new RevitInstanceInfo(
                r.Session.ProcessId,
                r.RevitVersion,
                string.Equals(r.Session.InstanceId, currentInstanceId, StringComparison.Ordinal)))
            .ToList();
    }

    private async Task<(SessionInfo Session, string RevitVersion)?> ProbeAsync(
        SessionInfo session,
        ClientSession? active,
        string? activeInstanceId,
        CancellationToken cancellationToken)
    {
        if (active is { IsConnected: true } && string.Equals(session.InstanceId, activeInstanceId, StringComparison.Ordinal))
        {
            return (session, active.Hello.HostVersion);
        }

        try
        {
            using ClientSession probe = await PipeClient.ConnectAsync(
                session,
                "BIMproxy.Server",
                _clientVersion,
                _limits.MaxMessageBytes,
                ProbeTimeout,
                _logger,
                cancellationToken).ConfigureAwait(false);

            if (!string.Equals(probe.Hello.HostKind, "revit", StringComparison.Ordinal)
                || probe.Hello.ProtocolVersion != IpcProtocol.Version)
            {
                return null;
            }

            return (session, probe.Hello.HostVersion);
        }
        catch (TransportException)
        {
            // Pipe unreachable or handshake timed out: this session is not ready.
            return null;
        }
        catch (JsonRpcException)
        {
            // Token rejected or protocol mismatch during handshake: not reachable by this server.
            return null;
        }
    }

    private static string? FindCurrentInstanceId(
        List<(SessionInfo Session, string RevitVersion)> reachable,
        string? activeInstanceId)
    {
        if (activeInstanceId is not null
            && reachable.Any(r => string.Equals(r.Session.InstanceId, activeInstanceId, StringComparison.Ordinal)))
        {
            return activeInstanceId;
        }

        if (TryGetPinnedProcessId(out int pinned))
        {
            return reachable.FirstOrDefault(r => r.Session.ProcessId == pinned).Session?.InstanceId;
        }

        return reachable.Count == 1 ? reachable[0].Session.InstanceId : null;
    }

    private static bool TryGetPinnedProcessId(out int processId) =>
        int.TryParse(Environment.GetEnvironmentVariable(TargetProcessVariable), NumberStyles.None, CultureInfo.InvariantCulture, out processId);

    private async Task<ClientSession> GetSessionAsync(CancellationToken cancellationToken)
    {
        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is { IsConnected: true })
            {
                return _session;
            }

            if (_session is not null)
            {
                _session.Connection.NotificationReceived -= OnConnectionNotification;
                _session.Dispose();
                _session = null;
            }

            IReadOnlyList<SessionInfo> live = _sessions.ListLive();
            // An explicit selection (pin) always wins; only an ambiguous choice is resolved by looking at open documents.
            SessionInfo? withDocuments = live.Count > 1 && !TryGetPinnedProcessId(out _)
                ? await TrySelectSingleInstanceWithDocumentsAsync(live, cancellationToken).ConfigureAwait(false)
                : null;
            SessionInfo target = withDocuments ?? SelectInstance(live);
            if (withDocuments is not null)
            {
                Volatile.Write(ref _autoSelectedProcessId, withDocuments.ProcessId);
            }

            try
            {
                _session = await PipeClient.ConnectAsync(target, "BIMproxy.Server", _clientVersion, _limits.MaxMessageBytes, ConnectTimeout, _logger, _incomingHandler, cancellationToken).ConfigureAwait(false);
                _session.Connection.NotificationReceived += OnConnectionNotification;
            }
            catch (TransportException ex)
            {
                throw new BimproxyException(ErrorCodes.RevitUnavailable, "Revit is running but the BIMproxy add-in cannot be reached.", "Wait a few seconds for Revit to finish starting, then retry. If it persists, restart Revit.", ex);
            }
            catch (JsonRpcException ex) when (ex.Code == JsonRpcErrorCodes.ProtocolMismatch)
            {
                throw new BimproxyException(ErrorCodes.RevitUnavailable, ex.Message, "Ask the user to install matching versions of the BIMproxy server and add-in.", ex);
            }
            catch (JsonRpcException ex)
            {
                LogRpcError(_logger, ex.Code, ex.Message);
                throw new BimproxyException(
                    ErrorCodes.RevitUnavailable,
                    "Revit is running but refused the connection of the BIMproxy server.",
                    "Ask the user to check that the BIMproxy add-in is enabled in Revit and that the server and the add-in come from the same installation; restarting Revit usually fixes a stale session.",
                    ex);
            }

            LogConnected(_logger, target.ProcessId, target.HostVersion);
            return _session;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// When several instances are connectable and exactly one has an open document (project or family), returns it.
    /// Returns null (the caller then refuses as before) when none or several have documents, or when an instance that
    /// is connectable cannot tell (for example Revit is busy in a dialog): never guess.
    /// </summary>
    private async Task<SessionInfo?> TrySelectSingleInstanceWithDocumentsAsync(IReadOnlyList<SessionInfo> live, CancellationToken cancellationToken)
    {
        Task<(SessionInfo Session, bool Connectable, bool? HasDocuments)>[] probes = live
            .Select(session => ProbeDocumentsAsync(session, cancellationToken))
            .ToArray();
        (SessionInfo Session, bool Connectable, bool? HasDocuments)[] results = await Task.WhenAll(probes).ConfigureAwait(false);

        List<(SessionInfo Session, bool Connectable, bool? HasDocuments)> connectable = results.Where(r => r.Connectable).ToList();
        if (connectable.Count < 2 || connectable.Any(r => r.HasDocuments is null))
        {
            return null;
        }

        List<SessionInfo> withDocuments = connectable.Where(r => r.HasDocuments == true).Select(r => r.Session).ToList();
        return withDocuments.Count == 1 ? withDocuments[0] : null;
    }

    private async Task<(SessionInfo Session, bool Connectable, bool? HasDocuments)> ProbeDocumentsAsync(SessionInfo session, CancellationToken cancellationToken)
    {
        try
        {
            using ClientSession probe = await PipeClient.ConnectAsync(
                session,
                "BIMproxy.Server",
                _clientVersion,
                _limits.MaxMessageBytes,
                ProbeTimeout,
                _logger,
                cancellationToken).ConfigureAwait(false);

            if (!string.Equals(probe.Hello.HostKind, "revit", StringComparison.Ordinal)
                || probe.Hello.ProtocolVersion != IpcProtocol.Version)
            {
                return (session, false, null);
            }

            try
            {
                using var statusCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                statusCts.CancelAfter(ProbeTimeout);
                using var empty = JsonDocument.Parse("{}");
                JsonElement raw = await probe.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, empty.RootElement.Clone(), statusCts.Token).ConfigureAwait(false);
                HostStatusResult? status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult);
                return (session, true, status is null ? null : status.Documents.Count > 0);
            }
            catch (TransportException)
            {
                // Connected but the status request failed: the document state is unknown.
                return (session, true, null);
            }
            catch (JsonRpcException)
            {
                return (session, true, null);
            }
            catch (JsonException)
            {
                return (session, true, null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Revit did not answer in time (busy, modal dialog): unknown.
                return (session, true, null);
            }
        }
        catch (TransportException)
        {
            return (session, false, null);
        }
        catch (JsonRpcException)
        {
            return (session, false, null);
        }
    }

    /// <summary>
    /// Returns the process id of the instance chosen by document state since the last call of this method (0 when none),
    /// so that the caller adds the <see cref="AutoSelectedWarningCode"/> warning to exactly one response.
    /// </summary>
    public int TakeAutoSelectedProcessId() => Interlocked.Exchange(ref _autoSelectedProcessId, 0);

    /// <summary>Adds the <c>revit_instance_auto_selected</c> warning to a response envelope; null when it is not a JSON object.</summary>
    internal static string? AddAutoSelectionWarning(string responseJson, int processId)
    {
        if (processId == 0)
        {
            return null;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(responseJson);
        }
        catch (JsonException)
        {
            // Not a JSON envelope: the response is sent as it is.
            return null;
        }

        if (parsed is not JsonObject root)
        {
            return null;
        }

        JsonArray warnings = root["warnings"] as JsonArray ?? [];
        root["warnings"] = warnings;
        warnings.Add(new JsonObject
        {
            ["code"] = AutoSelectedWarningCode,
            ["message"] =
                "Several Revit instances are running; BIMproxy picked the only one with an open document (process " +
                processId.ToString(CultureInfo.InvariantCulture) + "). Tell the user which Revit you work on if it may matter, " +
                "and ask them to set " + TargetProcessVariable + " to choose another one.",
        });
        return root.ToJsonString();
    }

    private static SessionInfo SelectInstance(IReadOnlyList<SessionInfo> live)
    {
        if (TryGetPinnedProcessId(out int pid))
        {
            return live.FirstOrDefault(s => s.ProcessId == pid)
                ?? throw new BimproxyException(ErrorCodes.RevitUnavailable, "The Revit process selected by " + TargetProcessVariable + " is not running with BIMproxy.", "Ask the user to start Revit or to update the server configuration.");
        }

        return live.Count switch
        {
            0 => throw new BimproxyException(ErrorCodes.RevitUnavailable, "No Revit instance with BIMproxy is running.", "Ask the user to start Revit (with the BIMproxy add-in installed) and open a model, then retry."),
            1 => live[0],
            _ => throw new BimproxyException(
                ErrorCodes.RevitInstanceAmbiguous,
                "Several Revit instances are running.",
                "Several Revit windows have a model open (or none has). Ask the user to close the Revit windows they do not want to use, then retry; a fixed choice is possible with " + TargetProcessVariable + ".",
                live.ToDictionary(s => "revit_" + s.ProcessId.ToString(CultureInfo.InvariantCulture), s => new ModelText(s.HostVersion, false, DataClass.Technical), StringComparer.Ordinal)),
        };
    }

    private async Task ResetAsync(ClientSession broken)
    {
        await _connectLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session, broken))
            {
                _session.Connection.NotificationReceived -= OnConnectionNotification;
                _session.Dispose();
                _session = null;
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private void OnConnectionNotification(object? sender, JsonRpcNotificationEventArgs e)
    {
        if (!string.Equals(e.Method, IpcProtocol.ProgressMethod, StringComparison.Ordinal) || e.Parameters is not { } parameters)
        {
            return;
        }

        ProgressParams? progress;
        try
        {
            progress = parameters.Deserialize(ContractsJsonContext.Default.ProgressParams);
        }
        catch (JsonException)
        {
            // Ignore malformed progress notification without disturbing the IPC connection.
            return;
        }

        if (progress is not null
            && progress.Total > 0
            && _progressHandlers.TryGetValue(progress.CallId, out Action<int, int>? handler))
        {
            handler(progress.Progress, progress.Total);
        }
    }

    [LoggerMessage(EventId = 2001, Level = LogLevel.Information, Message = "Connected to Revit {HostVersion} (process {ProcessId})")]
    private static partial void LogConnected(ILogger logger, int processId, string hostVersion);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Warning, Message = "Connection to Revit lost: {Reason}")]
    private static partial void LogConnectionLost(ILogger logger, string reason);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Warning, Message = "Add-in returned JSON-RPC error {Code}: {Message}")]
    private static partial void LogRpcError(ILogger logger, int code, string message);

    [LoggerMessage(EventId = 2005, Level = LogLevel.Warning, Message = "Tool arguments could not be serialized")]
    private static partial void LogInvalidArguments(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Error, Message = "Add-in returned an invalid tool result")]
    private static partial void LogInvalidResult(ILogger logger, Exception exception);
}
