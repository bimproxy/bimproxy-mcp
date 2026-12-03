// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Activity;

/// <summary>State of a tool call, shown in the BIMproxy window.</summary>
public enum ActivityState
{
    /// <summary>The request was received from the AI.</summary>
    Received,

    /// <summary>Waiting for Revit to become available.</summary>
    Queued,

    /// <summary>Waiting for Revit because a dialog is open, a document is synchronizing, or Revit is busy.</summary>
    WaitingForRevit,

    /// <summary>Reading the model.</summary>
    Reading,

    /// <summary>Modifying the model inside a transaction.</summary>
    Modifying,

    /// <summary>Completed successfully.</summary>
    Completed,

    /// <summary>Cancelled by the client or the user.</summary>
    Cancelled,

    /// <summary>Failed.</summary>
    Failed,
}

/// <summary>A change in the state of a tool call.</summary>
/// <param name="CallId">Call id.</param>
/// <param name="Tool">Tool name.</param>
/// <param name="State">New state.</param>
/// <param name="Timestamp">When the state changed.</param>
/// <param name="Duration">Total duration, for final states.</param>
/// <param name="ErrorCode">Error code, for failed calls.</param>
/// <param name="Cause">Optional technical cause when waiting for Revit (never model text).</param>
/// <param name="ProgressCurrent">Optional completed item count when progress is measurable.</param>
/// <param name="ProgressTotal">Optional total item count when progress is measurable.</param>
/// <param name="ClientName">Optional raw name of the MCP client that issued the call (never shown as is, see <c>ClientDisplayName</c>).</param>
/// <param name="IsInternal">True for a call BIMproxy issued itself (never asked for by the user); it stays in the journal but is not shown.</param>
public sealed record ActivityEvent(
    string CallId,
    string Tool,
    ActivityState State,
    DateTimeOffset Timestamp,
    TimeSpan? Duration,
    string? ErrorCode,
    string? Cause = null,
    int? ProgressCurrent = null,
    int? ProgressTotal = null,
    string? ClientName = null,
    bool IsInternal = false);

/// <summary>Connection state of the host, shown in the BIMproxy window.</summary>
public enum ConnectionState
{
    /// <summary>No MCP server connected.</summary>
    Disconnected,

    /// <summary>At least one MCP server connected and idle.</summary>
    Ready,
}

/// <summary>
/// Publishes activity to observers (the BIMproxy window). Events are raised on the publishing thread;
/// observers marshal to their own thread.
/// </summary>
public interface IActivityFeed
{
    /// <summary>Raised when a call changes state.</summary>
    event EventHandler<ActivityEvent>? ActivityChanged;

    /// <summary>Raised when the connection state changes.</summary>
    event EventHandler<ConnectionState>? ConnectionChanged;

    /// <summary>Gets the current connection state.</summary>
    ConnectionState Connection { get; }

    /// <summary>Publishes a call state change.</summary>
    /// <param name="activity">The event.</param>
    void Publish(ActivityEvent activity);

    /// <summary>Reports the number of authenticated connections.</summary>
    /// <param name="count">Number of connections.</param>
    void ReportConnections(int count);
}

/// <summary>Thread-safe default implementation of <see cref="IActivityFeed"/>.</summary>
public sealed class ActivityFeed : IActivityFeed
{
    private readonly object _gate = new();
    private ConnectionState _connection = ConnectionState.Disconnected;

    /// <inheritdoc />
    public event EventHandler<ActivityEvent>? ActivityChanged;

    /// <inheritdoc />
    public event EventHandler<ConnectionState>? ConnectionChanged;

    /// <inheritdoc />
    public ConnectionState Connection
    {
        get
        {
            lock (_gate)
            {
                return _connection;
            }
        }
    }

    /// <inheritdoc />
    public void Publish(ActivityEvent activity) => ActivityChanged?.Invoke(this, activity);

    /// <inheritdoc />
    public void ReportConnections(int count)
    {
        ConnectionState state = count > 0 ? ConnectionState.Ready : ConnectionState.Disconnected;
        lock (_gate)
        {
            if (state == _connection)
            {
                return;
            }

            _connection = state;
        }

        ConnectionChanged?.Invoke(this, state);
    }
}
