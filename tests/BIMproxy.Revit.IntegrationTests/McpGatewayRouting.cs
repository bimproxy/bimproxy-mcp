// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Calls a tool the way the AI does (ADR 0022): a core tool directly, any tool of an optional toolset through
/// <c>run_tool</c> (pure reads) or <c>run_write_tool</c> (everything else), chosen from the risk of its descriptor.
/// One place for every integration test, so no test calls an optional tool by name and gets <c>tool_not_found</c>.
/// </summary>
internal static class McpGatewayRouting
{
    private static readonly Dictionary<string, ToolDescriptor> Catalog = ToolCatalog.All.ToDictionary(d => d.Name, StringComparer.Ordinal);

    /// <summary>Returns the gateway to use for <paramref name="tool"/>, or null when it is called directly.</summary>
    public static string? GatewayFor(string tool)
    {
        if (!Catalog.TryGetValue(tool, out ToolDescriptor? descriptor) || descriptor.Toolset == Toolsets.Core)
        {
            return null;
        }

        return descriptor.Risk switch
        {
            RiskLevel.Read => GatewayTools.RunToolName,
            RiskLevel.Script when descriptor.Toolset == Toolsets.Expert => GatewayTools.RunWriteToolName,
            RiskLevel.Script => null,
            _ => GatewayTools.RunWriteToolName,
        };
    }

    /// <summary>Calls <paramref name="toolName"/> directly or through the right gateway.</summary>
    public static async ValueTask<CallToolResult> CallToolRoutedAsync(
        this McpClient client,
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments = null,
        IProgress<ProgressNotificationValue>? progress = null,
        RequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await PaceAsync(client, cancellationToken);
        string? gateway = GatewayFor(toolName);
        if (gateway is null)
        {
            return await client.CallToolAsync(toolName, arguments, progress, options, cancellationToken);
        }

        var wrapped = new Dictionary<string, object?>
        {
            ["tool"] = toolName,
            ["arguments"] = arguments ?? new Dictionary<string, object?>(),
        };
        return await client.CallToolAsync(gateway, wrapped, progress, options, cancellationToken);
    }

    // The server refuses more than 120 calls per minute (circuit breaker). Tests that sweep every tool stay below it.
    private const int MaxCallsPerWindow = 100;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(61);
    private static readonly ConditionalWeakTable<McpClient, Queue<DateTime>> Calls = new();

    private static async Task PaceAsync(McpClient client, CancellationToken cancellationToken)
    {
        Queue<DateTime> calls = Calls.GetValue(client, _ => new Queue<DateTime>());
        TimeSpan wait = TimeSpan.Zero;
        lock (calls)
        {
            DateTime now = DateTime.UtcNow;
            while (calls.Count > 0 && now - calls.Peek() > Window)
            {
                calls.Dequeue();
            }

            if (calls.Count >= MaxCallsPerWindow)
            {
                wait = Window - (now - calls.Peek());
            }
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken);
        }

        lock (calls)
        {
            calls.Enqueue(DateTime.UtcNow);
        }
    }
}
