// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;

namespace BIMproxy.Core.Activity;

/// <summary>Cancels active in-flight write calls from the BIMproxy window without coupling the UI to IPC or Revit internals.</summary>
public interface ICallCanceller
{
    /// <summary>Returns whether the call identified by <paramref name="callId"/> is active and cancellable.</summary>
    bool CanCancel(string callId);

    /// <summary>Requests cancellation of the active call identified by <paramref name="callId"/>.</summary>
    bool TryCancel(string callId);
}

/// <summary>
/// Thread-safe registry of active cancellable tool calls, linking external (client/IPC) cancellation with local
/// (BIMproxy window Cancel button) cancellation.
/// </summary>
public sealed class ActiveCallCanceller : ICallCanceller
{
    private readonly object _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _active = new(StringComparer.Ordinal);

    /// <summary>Registers an active cancellable call and returns a linked token registration.</summary>
    public CallCancellationRegistration Register(string callId, CancellationToken externalToken)
    {
        if (string.IsNullOrEmpty(callId))
        {
            throw new ArgumentException("Call id must not be empty.", nameof(callId));
        }

        var local = new CancellationTokenSource();
        CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(externalToken, local.Token);

        lock (_gate)
        {
            _active[callId] = local;
        }

        return new CallCancellationRegistration(this, callId, local, linked);
    }

    /// <inheritdoc />
    public bool CanCancel(string callId)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return false;
        }

        lock (_gate)
        {
            return _active.TryGetValue(callId, out CancellationTokenSource? source) && !source.IsCancellationRequested;
        }
    }

    /// <inheritdoc />
    public bool TryCancel(string callId)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return false;
        }

        CancellationTokenSource? source;
        lock (_gate)
        {
            if (!_active.TryGetValue(callId, out source))
            {
                return false;
            }
        }

        try
        {
            source.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // Call finished concurrently with the cancellation.
            return false;
        }
    }

    internal void Unregister(string callId, CancellationTokenSource local)
    {
        lock (_gate)
        {
            if (_active.TryGetValue(callId, out CancellationTokenSource? current) && ReferenceEquals(current, local))
            {
                _ = _active.Remove(callId);
            }
        }
    }
}

/// <summary>Scoped registration of one active cancellable call in <see cref="ActiveCallCanceller"/>.</summary>
public sealed class CallCancellationRegistration : IDisposable
{
    private readonly ActiveCallCanceller _owner;
    private readonly string _callId;
    private readonly CancellationTokenSource _local;
    private readonly CancellationTokenSource _linked;
    private int _disposed;

    internal CallCancellationRegistration(
        ActiveCallCanceller owner,
        string callId,
        CancellationTokenSource local,
        CancellationTokenSource linked)
    {
        _owner = owner;
        _callId = callId;
        _local = local;
        _linked = linked;
    }

    /// <summary>Gets the linked cancellation token cancelled by either the external caller or the BIMproxy window.</summary>
    public CancellationToken Token => _linked.Token;

    /// <summary>Whether cancellation was triggered locally (for example from the BIMproxy window).</summary>
    public bool IsLocallyCancelled => _local.IsCancellationRequested;

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _owner.Unregister(_callId, _local);
        _linked.Dispose();
        _local.Dispose();
    }
}
