// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Server.Tools;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BIMproxy.Server.Diagnostics;

/// <summary>
/// Logs MCP tool call metadata (tool name, correlation id, duration, error code) without ever logging
/// arguments, results, document titles, aliases, or exception messages.
/// </summary>
internal sealed partial class ToolCallLogging
{
    private const int MaxTokenLength = 64;

    private readonly ILogger<ToolCallLogging> _logger;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="logger">Logger.</param>
    public ToolCallLogging(ILogger<ToolCallLogging> logger)
    {
        _logger = logger;
    }

    /// <summary>Executes an MCP tool call and logs only technical metadata.</summary>
    /// <param name="sessions">Session toolset registry.</param>
    /// <param name="bridge">Tool call bridge.</param>
    /// <param name="request">MCP call request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The MCP tool call result.</returns>
    public async ValueTask<CallToolResult> ExecuteAsync(
        SessionToolsetRegistry sessions,
        ToolCallBridge bridge,
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        string toolName = FormatSafeIdentifier(request.Params?.Name, "(unknown)");
        string fallbackCorrelationId = Guid.NewGuid().ToString("N");
        long startedAt = Stopwatch.GetTimestamp();

        try
        {
            CallToolResult result = await BimproxyMcpServer.CallToolAsync(sessions, bridge, request, cancellationToken).ConfigureAwait(false);
            long durationMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

            if (result.IsError == true)
            {
                TryExtractErrorMetadata(result, out string? errorCode, out string? correlationId);
                LogToolFailed(
                    _logger,
                    toolName,
                    correlationId ?? fallbackCorrelationId,
                    durationMs,
                    errorCode ?? "unknown_error");
            }
            else
            {
                LogToolCompleted(_logger, toolName, fallbackCorrelationId, durationMs);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            long durationMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            LogToolCancelled(_logger, toolName, fallbackCorrelationId, durationMs);
            throw;
        }
#pragma warning disable CA1031 // Log technical metadata (type name only, never exception message) before rethrowing.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            long durationMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            LogToolException(_logger, ex.GetType().Name, toolName, fallbackCorrelationId, durationMs);
            throw;
        }
    }

    internal static void TryExtractErrorMetadata(CallToolResult result, out string? errorCode, out string? correlationId)
    {
        errorCode = null;
        correlationId = null;

        string? json = result.Content?.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("error", out JsonElement error)
                || error.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (error.TryGetProperty("code", out JsonElement codeElement) && codeElement.ValueKind == JsonValueKind.String)
            {
                errorCode = TryAcceptSafeToken(codeElement.GetString());
            }

            if (error.TryGetProperty("correlationId", out JsonElement idElement) && idElement.ValueKind == JsonValueKind.String)
            {
                correlationId = TryAcceptSafeToken(idElement.GetString());
            }
        }
        catch (JsonException)
        {
            // Non-JSON or malformed error body: log fallback metadata without touching the payload.
        }
    }

    private static string FormatSafeIdentifier(string? value, string fallback) =>
        TryAcceptSafeToken(value) ?? fallback;

    private static string? TryAcceptSafeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxTokenLength)
        {
            return null;
        }

        foreach (char c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            {
                return null;
            }
        }

        return value;
    }

    [LoggerMessage(EventId = 3001, Level = LogLevel.Information, Message = "Tool call completed: tool={ToolName} correlationId={CorrelationId} durationMs={DurationMs} errorCode=none")]
    private static partial void LogToolCompleted(ILogger logger, string toolName, string correlationId, long durationMs);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Warning, Message = "Tool call failed: tool={ToolName} correlationId={CorrelationId} durationMs={DurationMs} errorCode={ErrorCode}")]
    private static partial void LogToolFailed(ILogger logger, string toolName, string correlationId, long durationMs, string errorCode);

    [LoggerMessage(EventId = 3003, Level = LogLevel.Information, Message = "Tool call cancelled: tool={ToolName} correlationId={CorrelationId} durationMs={DurationMs} errorCode=cancelled")]
    private static partial void LogToolCancelled(ILogger logger, string toolName, string correlationId, long durationMs);

    [LoggerMessage(EventId = 3004, Level = LogLevel.Error, Message = "Tool call threw {ExceptionType}: tool={ToolName} correlationId={CorrelationId} durationMs={DurationMs} errorCode=internal_error")]
    private static partial void LogToolException(ILogger logger, string exceptionType, string toolName, string correlationId, long durationMs);
}
