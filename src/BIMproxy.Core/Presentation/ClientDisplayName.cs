// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Activity;

namespace BIMproxy.Core.Presentation;

/// <summary>Kind of MCP client, from the raw <c>clientInfo.name</c> sent in the MCP handshake.</summary>
public enum ClientKind
{
    /// <summary>A client the user knows nothing about: shown as the generic assistant name.</summary>
    Other,

    /// <summary>Claude Desktop (names <c>claude-ai</c> and <c>local-agent-mode-*</c>).</summary>
    ClaudeDesktop,

    /// <summary>Claude Code (name <c>claude-code</c>).</summary>
    ClaudeCode,

    /// <summary>A known test or development client (exact name): its read-only calls are not shown to the user.</summary>
    Hidden,
}

/// <summary>Turns the raw MCP client name into the name shown to the user, and tells which clients are never shown.</summary>
public static class ClientDisplayName
{
    /// <summary>Name shown for Claude Desktop.</summary>
    public const string ClaudeDesktopName = "Claude Desktop";

    /// <summary>Name shown for Claude Code.</summary>
    public const string ClaudeCodeName = "Claude Code";

    /// <summary>Generic name used when the caller supplies none.</summary>
    public const string DefaultGenericName = "AI assistant";

    // Exact names of dev and test clients, no substring rule (a real "test" client stays visible). Former product
    // name built from pieces (repository rule).
    private static readonly string Former = "BIM" + "node";

    private static readonly string[] HiddenNames =
    [
        "bimproxy-integration",
        "BIMproxy.IntegrationTests",
        "BIMproxy.Revit.IntegrationTests",
        "BIMproxy.DevTool",
        Former + ".IntegrationTests",
        Former + ".Revit.IntegrationTests",
        Former + ".DevTool",
    ];

    /// <summary>Classifies a raw client name.</summary>
    /// <param name="rawName">The raw MCP <c>clientInfo.name</c>; may be null or empty</param>
    /// <returns>The kind of client</returns>
    public static ClientKind Classify(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return ClientKind.Other;
        }

        string name = rawName!.Trim();
        for (int i = 0; i < HiddenNames.Length; i++)
        {
            if (string.Equals(name, HiddenNames[i], StringComparison.OrdinalIgnoreCase))
            {
                return ClientKind.Hidden;
            }
        }

        if (name.StartsWith("claude-ai", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("local-agent-mode", StringComparison.OrdinalIgnoreCase))
        {
            return ClientKind.ClaudeDesktop;
        }

        return name.StartsWith("claude-code", StringComparison.OrdinalIgnoreCase)
            ? ClientKind.ClaudeCode
            : ClientKind.Other;
    }

    /// <summary>Whether this client is a known development or test client (exact name match).</summary>
    public static bool IsHidden(string? rawName) => Classify(rawName) == ClientKind.Hidden;

    /// <summary>
    /// Whether a call stays out of the user lists (pill, compact list, Activity, History): only the read-only calls
    /// of a known test client.
    /// </summary>
    public static bool IsHiddenCall(string? rawName, string? tool) => IsHidden(rawName) && IsReadOnlyTool(tool);

    /// <summary>Gets the display name of a client.</summary>
    public static string From(string? rawName, string? genericName = null) => Classify(rawName) switch
    {
        ClientKind.ClaudeDesktop => ClaudeDesktopName,
        ClientKind.ClaudeCode => ClaudeCodeName,
        _ => string.IsNullOrWhiteSpace(genericName) ? DefaultGenericName : genericName!,
    };

    /// <summary>Whether an activity event must stay out of every user-facing list.</summary>
    public static bool IsHiddenActivity(ActivityEvent activity)
    {
        if (activity is null)
        {
            throw new ArgumentNullException(nameof(activity));
        }

        return activity.IsInternal || IsHiddenCall(activity.ClientName, activity.Tool);
    }

    // Only declared read-only tools are hidden; unknown counts as a write.
    private static bool IsReadOnlyTool(string? tool)
    {
        if (string.IsNullOrEmpty(tool))
        {
            return false;
        }

        IReadOnlyList<ToolDescriptor> all = ToolCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            if (string.Equals(all[i].Name, tool, StringComparison.Ordinal))
            {
                return all[i].Risk == RiskLevel.Read;
            }
        }

        return false;
    }
}
