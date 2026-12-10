// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Tools;

/// <summary>
/// Risk level declared by every tool. It drives MCP annotations, thresholds and enterprise policies. See
/// docs/adr/0006-tool-contract-model.md.
/// </summary>
public enum RiskLevel
{
    /// <summary>Reads model data.</summary>
    Read = 0,

    /// <summary>Does not change model elements but is not a pure read.</summary>
    View = 1,

    /// <summary>Creates or modifies elements or parameters.</summary>
    Write = 2,

    /// <summary>Deletes, purges or modifies in bulk.</summary>
    Destructive = 3,

    /// <summary>Executes arbitrary code.</summary>
    Script = 4,
}
