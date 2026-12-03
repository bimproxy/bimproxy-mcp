// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using BIMproxy.Contracts.Tools;
using BIMproxy.Server.Resources;
using ModelContextProtocol.Server;

namespace BIMproxy.Server.Tools;

/// <summary>
/// Per-session state of one MCP session: the active document watch and the resource subscriptions.
/// Only <see cref="Toolsets.Core"/> is listed directly; the other toolsets are reached through the gateway.
/// </summary>
internal sealed class ToolsetSessionState
{
    /// <summary>Gets the detector of active document changes of this MCP session.</summary>
    public ActiveDocumentWatch ActiveDocument { get; } = new();

    /// <summary>Gets the resource subscriptions of this MCP session.</summary>
    public ResourceSubscriptions Resources { get; } = new();

    /// <summary>Returns whether tools of <paramref name="toolset"/> are listed and callable directly: only <see cref="Toolsets.Core"/> is (ADR 0022); every other toolset goes through the gateway.</summary>
    public static bool IsEnabled(string toolset) => string.Equals(toolset, Toolsets.Core, StringComparison.Ordinal);
}

/// <summary>
/// Maps each active MCP session to its isolated <see cref="ToolsetSessionState"/>.
/// Uses <see cref="ModelContextProtocol.McpSession.SessionId"/> when the transport provides one,
/// and falls back to the session's <see cref="McpServerOptions"/> instance for single-session transports
/// such as stdio (because <c>request.Server</c> may be a per-request wrapper).
/// </summary>
internal sealed class SessionToolsetRegistry
{
    private readonly ConcurrentDictionary<string, ToolsetSessionState> _bySessionId = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<McpServerOptions, ToolsetSessionState> _byOptions = new();

    public ToolsetSessionState GetFor(McpServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!string.IsNullOrEmpty(server.SessionId))
        {
            return _bySessionId.GetOrAdd(server.SessionId, static _ => new ToolsetSessionState());
        }

        return _byOptions.GetOrCreateValue(server.ServerOptions);
    }
}
