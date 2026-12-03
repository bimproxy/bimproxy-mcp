// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Server.Tools;

/// <summary>
/// Unwraps <c>run_tool</c> and <c>run_write_tool</c> calls into the call of the optional tool they name (ADR 0022).
/// The inner call then follows the same path as a direct call.
/// </summary>
internal static class OptionalToolGateway
{
    private const string ToolProperty = "tool";
    private const string ArgumentsProperty = "arguments";

    /// <summary>
    /// Returns how a tool is called: directly, through <c>run_tool</c> (pure reads) or through <c>run_write_tool</c> (writes, and
    /// <c>view</c> tools that write files or change what the user sees); null when it cannot be called.
    /// </summary>
    public static string? CallWith(ToolDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.Equals(descriptor.Toolset, Toolsets.Core, StringComparison.Ordinal))
        {
            return GatewayTools.CallDirect;
        }

        return descriptor.Risk switch
        {
            RiskLevel.Read => GatewayTools.RunToolName,
            RiskLevel.Write or RiskLevel.Destructive or RiskLevel.View => GatewayTools.RunWriteToolName,
            RiskLevel.Script when string.Equals(descriptor.Toolset, Toolsets.Expert, StringComparison.Ordinal) => GatewayTools.RunWriteToolName,
            _ => null,
        };
    }

    /// <summary>Returns the exact gateway call that runs an optional tool, for the hint of a direct call refused with <c>tool_not_found</c>.</summary>
    public static string CallHint(ToolDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        string? gateway = CallWith(descriptor);
        if (gateway is null)
        {
            return $"'{descriptor.Name}' is not available through the gateway (only the tools of the expert toolset run scripts).";
        }

        return $"Call {gateway} with {{\"tool\": \"{descriptor.Name}\", \"arguments\": {{...}}}}; get the schema with describe_tool.";
    }

    /// <summary>
    /// Validates a gateway call and returns the inner tool name and arguments, or the error to return to the AI.
    /// </summary>
    public static ToolError? TryUnwrap(
        McpToolCatalog catalog,
        string gatewayName,
        IDictionary<string, JsonElement>? arguments,
        string callId,
        out string innerName,
        out IDictionary<string, JsonElement>? innerArguments)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        innerName = gatewayName;
        innerArguments = null;

        string usage = $"Pass {{\"tool\": \"<name>\", \"arguments\": {{...}}}} to {gatewayName}; get the schema with describe_tool.";
        if (arguments is null
            || !arguments.TryGetValue(ToolProperty, out JsonElement toolElement)
            || toolElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(toolElement.GetString()))
        {
            return Invalid("Missing tool name.", usage, callId, gatewayName, string.Empty);
        }

        foreach (string key in arguments.Keys)
        {
            if (!string.Equals(key, ToolProperty, StringComparison.Ordinal) && !string.Equals(key, ArgumentsProperty, StringComparison.Ordinal))
            {
                return Invalid("Unknown property in the gateway call.", usage, callId, gatewayName, key);
            }
        }

        string tool = toolElement.GetString()!;
        if (!catalog.TryGet(tool, out ToolDescriptor descriptor))
        {
            return new ToolError(
                ErrorCodes.ToolNotFound,
                "Unknown tool.",
                "Call describe_capabilities to see every tool and its toolset.",
                ErrorDetails.Technical(("gateway", gatewayName), ("tool", tool)),
                callId);
        }

        string? callWith = CallWith(descriptor);
        if (string.Equals(callWith, GatewayTools.CallDirect, StringComparison.Ordinal))
        {
            return Invalid("This tool is always available: call it directly.", $"Call '{tool}' directly instead of through {gatewayName}.", callId, gatewayName, tool);
        }

        if (callWith is null)
        {
            return Invalid("This tool cannot be called through the gateway.", "Only the tools of the expert toolset run scripts, through run_write_tool.", callId, gatewayName, tool);
        }

        if (!string.Equals(callWith, gatewayName, StringComparison.Ordinal))
        {
            return Invalid(
                gatewayName == GatewayTools.RunToolName ? "This tool changes the model, writes files or changes what the user sees." : "This tool only reads the model.",
                $"Call '{tool}' through {callWith}.",
                callId,
                gatewayName,
                tool);
        }

        Dictionary<string, JsonElement> inner = new(StringComparer.Ordinal);
        if (arguments.TryGetValue(ArgumentsProperty, out JsonElement argumentsElement))
        {
            if (argumentsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in argumentsElement.EnumerateObject())
                {
                    inner[property.Name] = property.Value.Clone();
                }
            }
            else if (argumentsElement.ValueKind != JsonValueKind.Null)
            {
                return Invalid("'arguments' must be an object.", usage, callId, gatewayName, tool);
            }
        }

        innerName = descriptor.Name;
        innerArguments = inner;
        return null;
    }

    private static ToolError Invalid(string message, string hint, string callId, string gateway, string tool) =>
        new(
            ErrorCodes.InvalidArguments,
            message,
            hint,
            ErrorDetails.Technical(("gateway", gateway), ("tool", tool)),
            callId);
}
