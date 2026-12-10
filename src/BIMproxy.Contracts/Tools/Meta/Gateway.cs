// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;

namespace BIMproxy.Contracts.Tools.Meta;

/// <summary>Arguments of <c>describe_tool</c>.</summary>
public sealed record DescribeToolRequest
{
    /// <summary>Gets the name of the tool to describe.</summary>
    [Description("Name of ONE tool to describe, as listed by describe_capabilities (for example 'create_sheet'). Give either 'tool' or 'tools', not both.")]
    public string? Tool { get; init; }

    /// <summary>Gets the names of several tools to describe in one call.</summary>
    [Description("Names of 1 to 10 tools to describe in one call (for example ['create_view', 'create_section']). The result 'data' is then an array of per-tool objects. Give either 'tool' or 'tools', not both.")]
    public IReadOnlyList<string>? Tools { get; init; }

    /// <summary>Gets a value indicating whether the JSON schema of the response 'data' is added.</summary>
    [Description("Also return 'outputSchema', the JSON schema of the tool's response 'data' (to write read_chain paths). Default false.")]
    public bool OutputSchema { get; init; }
}

/// <summary>Result of <c>describe_tool</c>.</summary>
/// <param name="Name">MCP tool name.</param>
/// <param name="Title">Short human-readable title.</param>
/// <param name="Toolset">Toolset the tool belongs to.</param>
/// <param name="Risk">Lowercase risk level.</param>
/// <param name="Annotations">MCP behavioral annotations.</param>
/// <param name="Description">Full description of the tool.</param>
/// <param name="InputSchema">JSON schema of the tool arguments.</param>
/// <param name="CallWith">How to call the tool: <c>direct</c>, <c>run_tool</c> or <c>run_write_tool</c>.</param>
/// <param name="OutputSchema">JSON schema of the response <c>data</c>, only when asked with <c>outputSchema: true</c>.</param>
[Description("Full description and input schema of one tool, and how to call it.")]
public sealed record DescribeToolResult(
    string Name,
    string Title,
    string Toolset,
    string Risk,
    ToolAnnotations Annotations,
    string Description,
    JsonElement InputSchema,
    string CallWith,
    JsonElement? OutputSchema = null);

/// <summary>Arguments of <c>run_tool</c> and <c>run_write_tool</c>.</summary>
public sealed record RunToolRequest
{
    /// <summary>Gets the name of the optional tool to run.</summary>
    [Description("Name of a tool of an optional toolset (see describe_capabilities and describe_tool).")]
    public required string Tool { get; init; }

    /// <summary>Gets the arguments object of the tool.</summary>
    [Description("Arguments object of the tool, matching the input schema returned by describe_tool.")]
    public IReadOnlyDictionary<string, JsonElement>? Arguments { get; init; }
}

/// <summary>Descriptors of the optional tools gateway (ADR 0022).</summary>
public static class GatewayTools
{
    /// <summary>MCP name of <c>describe_tool</c>.</summary>
    public const string DescribeToolName = "describe_tool";

    /// <summary>MCP name of the read gateway.</summary>
    public const string RunToolName = "run_tool";

    /// <summary>MCP name of the write gateway.</summary>
    public const string RunWriteToolName = "run_write_tool";

    /// <summary>Value of <see cref="DescribeToolResult.CallWith"/> for a tool exposed in tools/list.</summary>
    public const string CallDirect = "direct";

    /// <summary>Gets the descriptor of <c>describe_tool</c>.</summary>
    public static ToolDescriptor DescribeTool { get; } = new(
        name: DescribeToolName,
        version: 1,
        toolset: Toolsets.Core,
        risk: RiskLevel.Read,
        title: "Describe tool",
        description:
            "Returns the full description and input schema of any BIMproxy tool, with 'callWith': 'direct', 'run_tool' " +
            "(optional reads) or 'run_write_tool' (writes, exports and tools that change the user's view). Call it " +
            "before the first use of an optional tool. Pass every tool you plan to use in one call: 'tools' takes up to 10 names " +
            "and 'data' is then an array; 'tool' takes one name. 'outputSchema': true adds the schema of the response 'data'.",
        requestType: typeof(DescribeToolRequest),
        resultType: typeof(DescribeToolResult),
        modelFields: [],
        typicalResponseSize: "about 2 KB per tool",
        executesInServer: true);

    /// <summary>Gets the descriptor of <c>run_tool</c>.</summary>
    public static ToolDescriptor RunTool { get; } = new(
        name: RunToolName,
        version: 1,
        toolset: Toolsets.Core,
        risk: RiskLevel.Read,
        title: "Run optional read tool",
        description:
            "Runs a read tool of an optional toolset: 'tool' is its name, 'arguments' its arguments (schema from " +
            "describe_tool). The response is the tool's own. Refused: tools that write or change the view (use " +
            "run_write_tool) and core tools (call them directly).",
        requestType: typeof(RunToolRequest),
        resultType: typeof(JsonElement),
        modelFields: [],
        typicalResponseSize: "same as the called tool",
        executesInServer: true);

    /// <summary>Gets the descriptor of <c>run_write_tool</c>.</summary>
    public static ToolDescriptor RunWriteTool { get; } = new(
        name: RunWriteToolName,
        version: 1,
        toolset: Toolsets.Core,
        risk: RiskLevel.Write,
        title: "Run optional write tool",
        description:
            "Runs a write tool of an optional toolset (e.g. create_sheet, create_floor), also tools that write files " +
            "or change the user's view (export, show_elements): 'tool' is its name, 'arguments' its arguments (schema " +
            "from describe_tool, with dryRun, modelVersion, idempotencyKey). Same checks, confirmations, history and " +
            "undo as a direct write; the response is the tool's own. Pure reads are refused: use run_tool.",
        requestType: typeof(RunToolRequest),
        resultType: typeof(JsonElement),
        modelFields: [],
        typicalResponseSize: "same as the called tool",
        executesInServer: true,
        annotations: new ToolAnnotations(ReadOnly: false, Destructive: true, Idempotent: false, OpenWorld: false));
}
