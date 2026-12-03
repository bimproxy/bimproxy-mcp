// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Writes;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Server.Tools;

/// <summary>Outcome of waiting for user approval in the BIMproxy window in Revit.</summary>
internal enum ApprovalWaitOutcome
{
    /// <summary>The user clicked Approve in the BIMproxy window.</summary>
    Approved,

    /// <summary>The user clicked Refuse in the BIMproxy window.</summary>
    Refused,

    /// <summary>No decision arrived within the 2-minute timeout.</summary>
    TimedOut,

    /// <summary>Revit could not be reached or did not support window approval.</summary>
    Unavailable,
}

/// <summary>
/// Waits server-side for a user Approve/Refuse decision from the BIMproxy window in Revit without blocking
/// Revit's main thread or execution queue. Enforces the 2-minute timeout before returning
/// <see cref="ApprovalWaitOutcome.TimedOut"/> (mapped to <c>confirmation_declined</c>).
/// </summary>
internal sealed class ServerApprovalWaiter
{
    /// <summary>Optional environment variable overriding the approval timeout in milliseconds (automated tests only).</summary>
    public const string ApprovalTimeoutMsVariable = "BIMPROXY_APPROVAL_TIMEOUT_MS";

    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pending = new(StringComparer.Ordinal);
    private readonly TimeSpan _timeout;

    public ServerApprovalWaiter(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? ReadConfiguredTimeout();
    }

    /// <summary>Gets the effective approval timeout (2 minutes by default).</summary>
    public TimeSpan Timeout => _timeout;

    public async Task<ApprovalWaitOutcome> WaitForApprovalAsync(
        ApprovalRequestMessage request,
        Func<ApprovalRequestMessage, CancellationToken, Task<bool>> sendRequestAsync,
        Func<string, string, CancellationToken, Task> sendCancelAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sendRequestAsync);
        ArgumentNullException.ThrowIfNull(sendCancelAsync);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[request.ApprovalId] = tcs;

        try
        {
            bool delivered = await sendRequestAsync(request, cancellationToken).ConfigureAwait(false);
            if (!delivered)
            {
                return ApprovalWaitOutcome.Unavailable;
            }

            using var timeoutCts = new CancellationTokenSource(_timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            using (linkedCts.Token.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(), tcs))
            {
                try
                {
                    bool approved = await tcs.Task.ConfigureAwait(false);
                    return approved ? ApprovalWaitOutcome.Approved : ApprovalWaitOutcome.Refused;
                }
                catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    await sendCancelAsync(request.ApprovalId, "timeout", CancellationToken.None).ConfigureAwait(false);
                    return ApprovalWaitOutcome.TimedOut;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await sendCancelAsync(request.ApprovalId, "cancelled", CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
            }
        }
        finally
        {
            _ = _pending.TryRemove(request.ApprovalId, out _);
        }
    }

    /// <summary>Completes an in-flight wait when Revit sends <see cref="ApprovalProtocol.DecideMethod"/>.</summary>
    /// <param name="approvalId">Prompt id.</param>
    /// <param name="approved">True for Approve, false for Refuse.</param>
    /// <returns>True when a waiting approval was matched and completed.</returns>
    public bool TryComplete(string approvalId, bool approved)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            return false;
        }

        if (_pending.TryRemove(approvalId, out TaskCompletionSource<bool>? tcs))
        {
            return tcs.TrySetResult(approved);
        }

        return false;
    }

    private static TimeSpan ReadConfiguredTimeout()
    {
        string? raw = Environment.GetEnvironmentVariable(ApprovalTimeoutMsVariable);
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int ms)
            && ms >= 50)
        {
            return TimeSpan.FromMilliseconds(ms);
        }

        return ApprovalModeSettings.DefaultTimeout;
    }
}

/// <summary>
/// Handles Revit-to-Server IPC requests over the shared bidirectional pipe channel:
/// circuit breaker one-click re-arm and BIMproxy window approval decisions.
/// </summary>
internal sealed class ServerIncomingRpcHandler : IJsonRpcRequestHandler
{
    private readonly CircuitBreaker _circuitBreaker;
    private readonly ServerApprovalWaiter _approvals;

    public ServerIncomingRpcHandler(CircuitBreaker circuitBreaker, ServerApprovalWaiter approvals)
    {
        _circuitBreaker = circuitBreaker ?? throw new ArgumentNullException(nameof(circuitBreaker));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
    }

    public Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        if (string.Equals(method, CircuitBreakerProtocol.RearmMethod, StringComparison.Ordinal))
        {
            bool rearmed = _circuitBreaker.Rearm();
            JsonElement result = JsonSerializer.SerializeToElement(
                new CircuitBreakerRearmResult(rearmed),
                CircuitBreakerJsonContext.Default.CircuitBreakerRearmResult);
            return Task.FromResult(result);
        }

        if (string.Equals(method, ApprovalProtocol.DecideMethod, StringComparison.Ordinal))
        {
            ApprovalDecisionMessage? decision = null;
            if (parameters is { } payload)
            {
                try
                {
                    decision = payload.Deserialize(ApprovalJsonContext.Default.ApprovalDecisionMessage);
                }
                catch (JsonException)
                {
                    throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Invalid approval decision payload.");
                }
            }

            if (decision is null || string.IsNullOrWhiteSpace(decision.ApprovalId))
            {
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Missing approvalId.");
            }

            bool accepted = _approvals.TryComplete(decision.ApprovalId, decision.Approved);
            JsonElement result = JsonSerializer.SerializeToElement(
                new ApprovalDecisionAck(accepted),
                ApprovalJsonContext.Default.ApprovalDecisionAck);
            return Task.FromResult(result);
        }

        throw new JsonRpcException(JsonRpcErrorCodes.MethodNotFound, "Unknown server callback method.");
    }
}
