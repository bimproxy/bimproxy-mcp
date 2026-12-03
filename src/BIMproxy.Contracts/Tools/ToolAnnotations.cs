// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Tools;

/// <summary>
/// Standard MCP tool annotations. Values must be exact: AI clients use them to decide whether to ask the user.
/// </summary>
/// <param name="ReadOnly">The tool never modifies the Revit document (MCP <c>readOnlyHint</c>).</param>
/// <param name="Destructive">The tool may delete or irreversibly change data (MCP <c>destructiveHint</c>).</param>
/// <param name="Idempotent">Repeating the call with the same arguments has no additional effect (MCP <c>idempotentHint</c>).</param>
/// <param name="OpenWorld">The tool interacts with external entities (MCP <c>openWorldHint</c>). Always false: BIMproxy has no outbound network.</param>
public sealed record ToolAnnotations(bool ReadOnly, bool Destructive, bool Idempotent, bool OpenWorld)
{
    /// <summary>
    /// Returns the default annotations for a risk level. A descriptor may only deviate from these defaults
    /// towards more caution (enforced by contract tests).
    /// </summary>
    /// <param name="risk">The risk level of the tool.</param>
    /// <returns>The default annotations.</returns>
    public static ToolAnnotations DefaultFor(RiskLevel risk) => risk switch
    {
        RiskLevel.Read => new ToolAnnotations(ReadOnly: true, Destructive: false, Idempotent: true, OpenWorld: false),
        RiskLevel.View => new ToolAnnotations(ReadOnly: false, Destructive: false, Idempotent: false, OpenWorld: false),
        RiskLevel.Write => new ToolAnnotations(ReadOnly: false, Destructive: false, Idempotent: false, OpenWorld: false),
        RiskLevel.Destructive => new ToolAnnotations(ReadOnly: false, Destructive: true, Idempotent: false, OpenWorld: false),
        RiskLevel.Script => new ToolAnnotations(ReadOnly: false, Destructive: true, Idempotent: false, OpenWorld: false),
        _ => throw new System.ArgumentOutOfRangeException(nameof(risk), risk, "Unknown risk level."),
    };
}
