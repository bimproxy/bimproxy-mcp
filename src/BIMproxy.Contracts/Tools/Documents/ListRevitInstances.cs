// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Contracts.Tools.Documents;

/// <summary>Arguments of <c>list_revit_instances</c> (none).</summary>
public sealed record ListRevitInstancesRequest;

/// <summary>One running Revit session that has the BIMproxy add-in.</summary>
/// <param name="Pid">Windows process id of Revit. Set <c>BIMPROXY_REVIT_PID</c> in the server configuration to pin it.</param>
/// <param name="RevitVersion">Revit major version, e.g. <c>2027</c>.</param>
/// <param name="IsConnected">Whether this is the instance the server talks to (or will talk to on the next Revit call).</param>
[Description("A running Revit session that has the BIMproxy add-in.")]
public sealed record RevitInstanceInfo(int Pid, string RevitVersion, bool IsConnected);

/// <summary>Descriptor of <c>list_revit_instances</c>.</summary>
public static class ListRevitInstancesTool
{
    /// <summary>MCP tool name.</summary>
    public const string Name = "list_revit_instances";

    /// <summary>Gets the descriptor.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Documents,
        risk: RiskLevel.Read,
        title: "List Revit instances",
        description:
            "Lists the Revit sessions on this computer that run the BIMproxy add-in: pid, Revit version and " +
            "isConnected (true for the instance this server talks to: the one selected by BIMPROXY_REVIT_PID, " +
            "otherwise the only running one). With several instances and none selected, none is marked and Revit tools " +
            "fail with revit_instance_ambiguous: ask the user which one to use. Dead or incompatible sessions are not " +
            "listed. Not paginated; works even when Revit is busy. The result carries no user, machine or document " +
            "name.",
        requestType: typeof(ListRevitInstancesRequest),
        resultType: typeof(Page<RevitInstanceInfo>),
        modelFields: [],
        typicalResponseSize: "about 60 bytes per instance",
        executesInServer: true);
}
