// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Json;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Idempotency;

/// <summary>
/// Coordinates idempotent execution of Write, Destructive and Script calls (ADR 0020 §9):
/// canonical request hashing (without <c>confirm</c> or <c>idempotencyKey</c>), replay with <c>replayed: true</c>,
/// <c>idempotency_conflict</c> on argument mismatch, and awaiting concurrent in-flight executions for the same key.
/// </summary>
public sealed class IdempotencyCoordinator
{
    /// <summary>Default retention window for stored idempotency records (24 hours).</summary>
    public static readonly TimeSpan DefaultExpiry = TimeSpan.FromHours(24);

    /// <summary>
    /// Default life of a server-derived key when <c>idempotencyKey</c> is omitted (3 minutes: the default call timeout of 120 seconds
    /// plus a margin). A caller passes the timeout of the tool it runs, so that a retry after a timeout still replays.
    /// </summary>
    public static readonly TimeSpan DefaultAutoKeyWindow = TimeSpan.FromMinutes(3);

    private readonly object _gate = new();
    private readonly Dictionary<string, InFlightCall> _inFlight = new(StringComparer.Ordinal);
    private readonly IIdempotencyStore _store;
    private readonly EgressFilter _egress;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _expiry;
    private readonly TimeSpan _autoKeyWindow;
    private int _autoKeyEpoch;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="store">Backing idempotency store.</param>
    /// <param name="egress">Egress filter used to mark replayed responses and build conflict errors.</param>
    /// <param name="utcNow">Optional clock for testing; defaults to <see cref="DateTimeOffset.UtcNow"/>.</param>
    /// <param name="expiry">Optional record expiry; defaults to 24 hours.</param>
    /// <param name="autoKeyWindow">Optional derived-key window; defaults to 3 minutes.</param>
    public IdempotencyCoordinator(
        IIdempotencyStore store,
        EgressFilter egress,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? expiry = null,
        TimeSpan? autoKeyWindow = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _egress = egress ?? throw new ArgumentNullException(nameof(egress));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _expiry = expiry ?? DefaultExpiry;
        _autoKeyWindow = autoKeyWindow ?? DefaultAutoKeyWindow;
        _ = _store.PurgeExpired(_utcNow());
    }

    /// <summary>
    /// Forgets every server-derived key: a call repeated after an undo is a new call, not a replay of the undone one.
    /// Keys supplied by the caller are kept (the caller chose to reuse them), and so are the keys of <c>undo_action</c> (a retry of an undo replays).
    /// </summary>
    public void InvalidateAutoKeys() => _ = Interlocked.Increment(ref _autoKeyEpoch);

    /// <summary>Executes or replays one write call under idempotency protection.</summary>
    /// <param name="tool">MCP tool name.</param>
    /// <param name="arguments">Raw JSON arguments as sent by the AI (aliases intact, before rehydration).</param>
    /// <param name="callId">Correlation id of this call.</param>
    /// <param name="executeAsync">Delegate executing the write call when not cached or in flight.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="autoKeyWindow">
    /// How long a call without <c>idempotencyKey</c> is remembered: at least the timeout of the tool, so that an identical retry after
    /// a timeout replays instead of applying the change twice. Defaults to the value given to the constructor.
    /// </param>
    /// <param name="scope">
    /// The resolved document id the call targets (null when unknown). It is part of a server-derived key, so the same call on
    /// another document is never replayed.
    /// </param>
    /// <returns>The live or replayed result.</returns>
    public async Task<ToolCallResult> ExecuteAsync(
        string tool,
        JsonElement arguments,
        string callId,
        Func<CancellationToken, Task<ToolCallResult>> executeAsync,
        CancellationToken cancellationToken,
        TimeSpan? autoKeyWindow = null,
        string? scope = null)
    {
        if (string.IsNullOrEmpty(tool))
        {
            throw new ArgumentException("Tool name must not be empty.", nameof(tool));
        }

        if (executeAsync is null)
        {
            throw new ArgumentNullException(nameof(executeAsync));
        }

        // A dry run changes nothing: it is never stored, never replayed and never reserves a key (the real call that follows
        // usually reuses it), whatever its key.
        if (IsDryRun(arguments))
        {
            return await executeAsync(cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset now = _utcNow();
        string key;
        string requestHash;
        bool autoKey;
        try
        {
            key = ResolveKeyAndHash(tool, arguments, scope, out requestHash, out autoKey);
        }
        catch (BimproxyException ex)
        {
            return _egress.Failure(ex, callId);
        }

        InFlightCall? waitTarget = null;
        InFlightCall? ownedCall = null;

        lock (_gate)
        {
            if (_store.TryGet(key, now) is { } stored)
            {
                if (!string.Equals(stored.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    return ConflictError(key, callId);
                }

                ToolCallResult? cached = DeserializeResult(stored.ResultJson);
                if (cached is not null)
                {
                    return EgressFilter.ReplayStored(cached);
                }
            }

            if (_inFlight.TryGetValue(key, out InFlightCall? running))
            {
                if (!string.Equals(running.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    return ConflictError(key, callId);
                }

                waitTarget = running;
            }
            else
            {
                ownedCall = new InFlightCall(requestHash);
                _inFlight[key] = ownedCall;
            }
        }

        if (waitTarget is not null)
        {
            ToolCallResult waited = await WaitForInFlightAsync(waitTarget.Completion.Task, cancellationToken).ConfigureAwait(false);
            return waited.IsError ? waited : EgressFilter.ReplayStored(waited);
        }

        try
        {
            ToolCallResult result = await executeAsync(cancellationToken).ConfigureAwait(false);
            if (!result.IsError)
            {
                DateTimeOffset completedAt = _utcNow();
                string serialized = JsonSerializer.Serialize(result, ContractsJsonContext.Default.ToolCallResult);
                _store.Put(new IdempotencyRecord(
                    key,
                    tool,
                    requestHash,
                    serialized,
                    completedAt,
                    completedAt + (autoKey ? autoKeyWindow ?? _autoKeyWindow : _expiry)));
            }

            _ = ownedCall!.Completion.TrySetResult(result);
            return result;
        }
        catch (OperationCanceledException ex)
        {
            _ = ownedCall!.Completion.TrySetCanceled(ex.CancellationToken.CanBeCanceled ? ex.CancellationToken : cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            _ = ownedCall!.Completion.TrySetException(ex);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(key, out InFlightCall? current) && ReferenceEquals(current, ownedCall))
                {
                    _ = _inFlight.Remove(key);
                }
            }
        }
    }

    // Computes the idempotency key (client-supplied or derived 'auto:...') and the SHA-256 request hash of the tool and canonical
    // arguments (excluding confirm and idempotencyKey).
    private string ResolveKeyAndHash(string tool, JsonElement arguments, string? scope, out string requestHash, out bool autoKey)
    {
        string? suppliedKey = null;
        if (arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("idempotencyKey", out JsonElement keyElement)
            && keyElement.ValueKind != JsonValueKind.Null)
        {
            if (keyElement.ValueKind != JsonValueKind.String || !IdempotencyKeys.IsValid(keyElement.GetString()))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Invalid 'idempotencyKey': expected 1 to 128 printable ASCII characters without spaces.",
                    "Generate a UUID or short ASCII token for 'idempotencyKey', or omit it.");
            }

            suppliedKey = keyElement.GetString()!;
        }

        string canonical = CanonicalizeArguments(arguments);
        requestHash = CanonicalJson.Sha256Hex(tool + "\n" + canonical);

        // A derived key does not depend on the time: the record of the call lives as long as the window, so a retry at any moment
        // of the window finds it (a time bucket would split a retry that crosses the edge of the bucket).
        autoKey = suppliedKey is null;
        // An undo names the call it reverses: repeating it is a retry (it replays), whatever was undone before, so its key ignores the epoch.
        int epoch = string.Equals(tool, UndoActionTool.Name, StringComparison.Ordinal) ? 0 : Volatile.Read(ref _autoKeyEpoch);
        return suppliedKey ?? IdempotencyKeys.DeriveStable(tool, canonical, scope, epoch);
    }

    private static bool IsDryRun(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("dryRun", out JsonElement dryRun)
        && dryRun.ValueKind == JsonValueKind.True;

    /// <summary>Canonicalizes JSON arguments by recursively sorting object properties and stripping root <c>confirm</c> and <c>idempotencyKey</c>.</summary>
    /// <param name="arguments">Raw JSON arguments.</param>
    /// <param name="additionalRootExclusions">Other root properties to leave out (for example <c>modelVersion</c>).</param>
    /// <returns>Canonical JSON text.</returns>
    public static string CanonicalizeArguments(JsonElement arguments, params string[] additionalRootExclusions) =>
        CanonicalJson.Canonicalize(arguments, [.. additionalRootExclusions, "confirm", "idempotencyKey"]);

    private static ToolCallResult? DeserializeResult(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, ContractsJsonContext.Default.ToolCallResult);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<ToolCallResult> WaitForInFlightAsync(Task<ToolCallResult> inFlightTask, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return await inFlightTask.ConfigureAwait(false);
        }

        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelled))
        {
            Task finished = await Task.WhenAny(inFlightTask, cancelled.Task).ConfigureAwait(false);
            if (finished == cancelled.Task)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            return await inFlightTask.ConfigureAwait(false);
        }
    }

    private ToolCallResult ConflictError(string key, string callId) =>
        _egress.Failure(
            new BimproxyException(
                ErrorCodes.IdempotencyConflict,
                "This idempotencyKey was already used with different arguments.",
                "Use a new idempotencyKey for a different change, or retry with the exact same arguments.",
                ErrorDetails.Technical(("idempotencyKey", key))),
            callId);

    private sealed class InFlightCall
    {
        public InFlightCall(string requestHash)
        {
            RequestHash = requestHash;
        }

        public string RequestHash { get; }

        public TaskCompletionSource<ToolCallResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
