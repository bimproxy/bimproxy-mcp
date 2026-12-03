// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;

namespace BIMproxy.Contracts.Tools.Meta;

/// <summary>Arguments of <c>describe_capabilities</c>.</summary>
public sealed record DescribeCapabilitiesRequest
{
    /// <summary>Gets the optional toolset to restrict the answer to.</summary>
    [Description("Optional toolset name (for example 'sheets'): list only the tools of this toolset. Omit to list every toolset (compact). With a toolset, each tool also carries a one-sentence 'summary'. MCP annotations of a tool are returned by describe_tool.")]
    public string? Toolset { get; init; }
}

/// <summary>Compact description of one tool exposed by a toolset.</summary>
/// <param name="Name">MCP tool name.</param>
/// <param name="Title">Short human-readable title.</param>
/// <param name="Risk">Lowercase risk level (<c>read</c>, <c>view</c>, <c>write</c>, <c>destructive</c>, <c>script</c>).</param>
/// <param name="Summary">First sentence of the description (at most 160 characters); only present when a toolset is given.</param>
[Description("Compact summary of one tool (annotations: see describe_tool).")]
public sealed record ToolCapability(
    string Name,
    string Title,
    string Risk,
    string? Summary = null);

/// <summary>Summary of one toolset and its tools.</summary>
/// <param name="Name">Stable toolset name.</param>
/// <param name="Description">One-line description of the toolset.</param>
/// <param name="ToolCount">Number of tools currently implemented in this toolset (0 when the toolset has no tool yet).</param>
/// <param name="Tools">Tools belonging to this toolset.</param>
[Description("One toolset and its tools.")]
public sealed record ToolsetCapability(
    string Name,
    string Description,
    int ToolCount,
    IReadOnlyList<ToolCapability> Tools);

/// <summary>Effective permission state for gated capabilities.</summary>
/// <param name="Script">State of arbitrary C# script execution (<c>disabled</c> until explicitly enabled by the user).</param>
[Description("Permission state of gated capabilities.")]
public sealed record PermissionsState(string Script);

/// <summary>Result of <c>describe_capabilities</c>.</summary>
/// <param name="TotalToolCount">Total number of tools across all toolsets.</param>
/// <param name="Permissions">Effective permission state for gated capabilities.</param>
/// <param name="Toolsets">Every known toolset in canonical order, including planned toolsets with zero tools.</param>
[Description("Complete, compact catalog of BIMproxy toolsets, tools, risk levels and permissions.")]
public sealed record CapabilitiesResult(
    int TotalToolCount,
    PermissionsState Permissions,
    IReadOnlyList<ToolsetCapability> Toolsets);

/// <summary>Descriptor of <c>describe_capabilities</c>.</summary>
public static class DescribeCapabilitiesTool
{
    /// <summary>MCP tool name.</summary>
    public const string Name = "describe_capabilities";

    /// <summary>Gets the descriptor.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Core,
        risk: RiskLevel.Read,
        title: "Describe capabilities",
        description:
            "Lists every toolset with its one-line summary and its tools (name, title, risk), plus the state of gated capabilities such as scripts. " +
            "Most tools are not listed directly: find one here (pass 'toolset' for one group only: tools then carry a 'summary'), get the schemas of all the tools you plan to use with ONE describe_tool call ('tools': [...]), then call it with run_tool (reads) or run_write_tool (writes). " +
            "Runs in the server, read-only.",
        requestType: typeof(DescribeCapabilitiesRequest),
        resultType: typeof(CapabilitiesResult),
        modelFields: [],
        typicalResponseSize: "about 13 KB for every toolset, 1 to 4 KB for one toolset (with a summary per tool)",
        executesInServer: true);
}
