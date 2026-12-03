// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Responses;
using BIMproxy.Server.Prompts;
using BIMproxy.Server.Resources;
using BIMproxy.Server.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BIMproxy.Server;

/// <summary>
/// Builds the MCP server configuration and handlers (capabilities, session-scoped tool listing, tool call dispatch).
/// Shared between the stdio host and in-process protocol tests.
/// </summary>
internal static class BimproxyMcpServer
{
    public static void ConfigureMetadata(McpServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ServerInfo = new Implementation
        {
            Name = "bimproxy",
            Title = "BIMproxy for Autodesk Revit",
            Version = typeof(BimproxyMcpServer).Assembly.GetName().Version?.ToString() ?? "0.0.0",
        };
        options.ServerInstructions = ServerInstructions.Text;
        options.Capabilities = new ServerCapabilities
        {
            Tools = new ToolsCapability { ListChanged = false },
            Resources = new ResourcesCapability { Subscribe = true, ListChanged = false },
            Prompts = new PromptsCapability { ListChanged = false },
        };
    }

    public static McpServerOptions CreateOptions(
        McpToolCatalog catalog,
        SessionToolsetRegistry sessions,
        ToolCallBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(bridge);

        var options = new McpServerOptions();
        ConfigureMetadata(options);
        options.Handlers = new McpServerHandlers
        {
            ListToolsHandler = (request, _) => ListTools(catalog),
            CallToolHandler = (request, cancellationToken) => CallToolAsync(sessions, bridge, request, cancellationToken),
            ListResourcesHandler = (_, _) => ListResources(),
            ListResourceTemplatesHandler = (_, _) => ListResourceTemplates(),
            ReadResourceHandler = (request, cancellationToken) => ReadResourceAsync(sessions, bridge, request, cancellationToken),
            SubscribeToResourcesHandler = (request, _) => Subscribe(sessions, request),
            UnsubscribeFromResourcesHandler = (request, _) => Unsubscribe(sessions, request),
            ListPromptsHandler = (_, _) => ListPrompts(),
            GetPromptHandler = (request, _) => GetPrompt(request),
        };
        return options;
    }

    public static ValueTask<ListToolsResult> ListTools(McpToolCatalog catalog) =>
        ValueTask.FromResult(new ListToolsResult { Tools = [.. catalog.GetListedTools()] });

    public static async ValueTask<CallToolResult> CallToolAsync(
        SessionToolsetRegistry sessions,
        ToolCallBridge bridge,
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        CallToolRequestParams parameters = request.Params ?? throw new InvalidOperationException("tools/call without parameters.");
        ToolsetSessionState state = sessions.GetFor(request.Server);
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicitAsync =
            request.Server.ClientCapabilities?.Elicitation is not null
                ? (elicitParams, ct) => request.Server.ElicitAsync(elicitParams, ct)
                : null;
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync =
            parameters.ProgressToken is { } progressToken
                ? (done, total, ct) => new ValueTask(request.Server.NotifyProgressAsync(
                    progressToken,
                    new ProgressNotificationValue { Progress = done, Total = total },
                    cancellationToken: ct))
                : null;
        CallToolResult result = await bridge.CallAsync(
            parameters.Name,
            parameters.Arguments,
            state,
            request.Server.ClientInfo?.Name,
            cancellationToken,
            elicitAsync,
            reportProgressAsync).ConfigureAwait(false);
        await NotifyResourceUpdatesAsync(request.Server, state, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public static ValueTask<ListResourcesResult> ListResources() =>
        ValueTask.FromResult(new ListResourcesResult { Resources = BimproxyResources.ListActive() });

    public static ValueTask<ListResourceTemplatesResult> ListResourceTemplates() =>
        ValueTask.FromResult(new ListResourceTemplatesResult { ResourceTemplates = BimproxyResources.ListTemplates() });

    public static async ValueTask<ReadResourceResult> ReadResourceAsync(
        SessionToolsetRegistry sessions,
        ToolCallBridge bridge,
        RequestContext<ReadResourceRequestParams> request,
        CancellationToken cancellationToken)
    {
        string uri = request.Params?.Uri ?? string.Empty;
        ResourceTarget target = BimproxyResources.Parse(uri)
            ?? throw new McpProtocolException("Unknown resource. Call resources/list.", McpErrorCode.ResourceNotFound);
        CallToolResult result = await bridge.ReadResourceAsync(
            target.Definition.Tool,
            BimproxyResources.BuildArguments(target),
            request.Server.ClientInfo?.Name,
            cancellationToken).ConfigureAwait(false);
        string text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "{}";
        if (result.IsError == true)
        {
            throw ToProtocolException(text);
        }

        ToolsetSessionState state = sessions.GetFor(request.Server);
        await NotifyResourceUpdatesAsync(request.Server, state, result, cancellationToken).ConfigureAwait(false);
        return new ReadResourceResult
        {
            Contents = [new TextResourceContents { Uri = uri, MimeType = BimproxyResources.MimeType, Text = text }],
        };
    }

    /// <summary>
    /// Turns the error envelope of a failed resource read into an MCP error: a resource that cannot be read must not look like a
    /// successful resource body. The message carries the (already egress-filtered) message and hint of the envelope.
    /// </summary>
    internal static McpProtocolException ToProtocolException(string envelopeText)
    {
        string message = "The resource could not be read.";
        McpErrorCode code = McpErrorCode.InternalError;
        try
        {
            using JsonDocument document = JsonDocument.Parse(envelopeText);
            if (document.RootElement.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.Object)
            {
                string? errorCode = error.TryGetProperty("code", out JsonElement c) ? c.GetString() : null;
                string? text = error.TryGetProperty("message", out JsonElement m) ? m.GetString() : null;
                string? hint = error.TryGetProperty("hint", out JsonElement h) ? h.GetString() : null;
                message = string.Join(" ", new[] { text, hint }.Where(part => !string.IsNullOrWhiteSpace(part)));
                if (errorCode is not null)
                {
                    message = "[" + errorCode + "] " + message;
                }

                if (string.Equals(errorCode, ErrorCodes.InvalidArguments, StringComparison.Ordinal))
                {
                    code = McpErrorCode.InvalidParams;
                }
            }
        }
        catch (JsonException)
        {
            // The envelope is not JSON (should not happen): the generic message is returned.
        }

        return new McpProtocolException(message, code);
    }

    public static ValueTask<EmptyResult> Subscribe(SessionToolsetRegistry sessions, RequestContext<SubscribeRequestParams> request)
    {
        string uri = request.Params?.Uri ?? string.Empty;
        _ = BimproxyResources.Parse(uri)
            ?? throw new McpProtocolException("Unknown resource. Call resources/list.", McpErrorCode.ResourceNotFound);
        sessions.GetFor(request.Server).Resources.Subscribe(uri);
        return ValueTask.FromResult(new EmptyResult());
    }

    public static ValueTask<EmptyResult> Unsubscribe(SessionToolsetRegistry sessions, RequestContext<UnsubscribeRequestParams> request)
    {
        sessions.GetFor(request.Server).Resources.Unsubscribe(request.Params?.Uri ?? string.Empty);
        return ValueTask.FromResult(new EmptyResult());
    }

    public static ValueTask<ListPromptsResult> ListPrompts() =>
        ValueTask.FromResult(new ListPromptsResult { Prompts = BimproxyPrompts.List() });

    public static ValueTask<GetPromptResult> GetPrompt(RequestContext<GetPromptRequestParams> request) =>
        ValueTask.FromResult(BimproxyPrompts.Get(request.Params?.Name, request.Params?.Arguments));

    private static async Task NotifyResourceUpdatesAsync(
        McpServer server,
        ToolsetSessionState state,
        CallToolResult result,
        CancellationToken cancellationToken)
    {
        if (result.IsError == true)
        {
            return;
        }

        // From the 2026-07-28 revision the SDK tracks subscriptions (subscriptions/listen) and forwards only subscribed URIs.
        bool sdkTracksSubscriptions = string.CompareOrdinal(server.NegotiatedProtocolVersion, "2026-07-28") >= 0;
        IReadOnlyList<string> stale = state.Resources.Observe(result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text, sdkTracksSubscriptions);
        foreach (string uri in stale)
        {
            await server.SendNotificationAsync(
                NotificationMethods.ResourceUpdatedNotification,
                new ResourceUpdatedNotificationParams { Uri = uri },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
