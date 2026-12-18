// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Server.Expert.Api;
using BIMproxy.Server.Revit;

namespace BIMproxy.Server.Tools;

/// <summary>Result of executing a server-side tool.</summary>
internal sealed record ServerToolExecutionResult(ToolCallResult Result);

/// <summary>
/// Executes tools marked <see cref="ToolDescriptor.ExecutesInServer"/> inside the MCP server without IPC. Every
/// response goes through the server's <see cref="EgressFilter"/> with <c>document</c> set to null.
/// </summary>
internal sealed class ServerToolExecutor
{
    private const string ScriptPermissionDisabled = "disabled";
    private const string ScriptPermissionAsk = "ask_each_time";
    private const string ScriptPermissionTrusted = "trusted_until_revit_closes";
    private const int MaxDescribedTools = 10;
    private const int MaxSummaryLength = 160;

    private readonly McpToolCatalog _catalog;
    private readonly EgressFilter _egress;
    private readonly RevitGateway _gateway;
    private readonly Func<BIMproxy.Core.Expert.ExpertSettings>? _expertSettings;
    private readonly RevitApiLookup? _apiLookup;

    public ServerToolExecutor(McpToolCatalog catalog, EgressFilter egress, RevitGateway gateway, Func<BIMproxy.Core.Expert.ExpertSettings>? expertSettings = null, RevitApiLookup? apiLookup = null)
    {
        _catalog = catalog;
        _egress = egress;
        _gateway = gateway;
        _expertSettings = expertSettings;
        _apiLookup = apiLookup;
    }

    public async Task<ServerToolExecutionResult> ExecuteAsync(
        ToolDescriptor descriptor,
        JsonElement arguments,
        string callId,
        CancellationToken cancellationToken)
    {
        try
        {
            return descriptor.Name switch
            {
                DescribeCapabilitiesTool.Name => ExecuteDescribeCapabilities(descriptor, arguments),
                GatewayTools.DescribeToolName => ExecuteDescribeTool(descriptor, arguments),
                ListRevitInstancesTool.Name => await ExecuteListRevitInstancesAsync(descriptor, arguments, cancellationToken).ConfigureAwait(false),
                DescribeRevitApiTool.Name => await ExecuteDescribeRevitApiAsync(descriptor, arguments, cancellationToken).ConfigureAwait(false),
                _ => throw new BimproxyException(
                    ErrorCodes.ToolNotFound,
                    "No server handler is registered for this tool.",
                    "Call tools/list to see the available tools."),
            };
        }
        catch (BimproxyException ex)
        {
            return new ServerToolExecutionResult(_egress.Failure(ex, callId));
        }
    }

    private ServerToolExecutionResult ExecuteDescribeCapabilities(ToolDescriptor descriptor, JsonElement arguments)
    {
        DescribeCapabilitiesRequest request = DeserializeOrThrow(
            arguments,
            ContractsJsonContext.Default.DescribeCapabilitiesRequest,
            "Invalid arguments for describe_capabilities.",
            "Pass an empty object {} to list every toolset, or {\"toolset\": \"<name>\"} to list one.");

        ToolsetDefinition? only = null;
        if (!string.IsNullOrWhiteSpace(request.Toolset))
        {
            only = ResolveToolsetOrThrow(request.Toolset);
        }

        var toolsets = new List<ToolsetCapability>(_catalog.Toolsets.Count);
        foreach (ToolsetDefinition definition in _catalog.Toolsets)
        {
            if (only is not null && !string.Equals(definition.Name, only.Name, StringComparison.Ordinal))
            {
                continue;
            }

            IReadOnlyList<ToolDescriptor> descriptors = _catalog.GetDescriptorsForToolset(definition.Name);
            var tools = new List<ToolCapability>(descriptors.Count);
            foreach (ToolDescriptor tool in descriptors)
            {
                tools.Add(new ToolCapability(
                    tool.Name,
                    tool.Title,
                    FormatRisk(tool.Risk),
                    only is null ? null : Summarize(tool.Description)));
            }

            toolsets.Add(new ToolsetCapability(
                definition.Name,
                definition.Description,
                tools.Count,
                tools));
        }

        var data = new CapabilitiesResult(
            TotalToolCount: _catalog.Descriptors.Count,
            Permissions: new PermissionsState(ScriptPermission()),
            Toolsets: toolsets);

        var response = new ToolResponse<CapabilitiesResult>(
            data,
            Document: null,
            ModelVersion: null,
            Units: null,
            UntrustedFields: descriptor.UntrustedFields,
            Warnings: []);

        return new ServerToolExecutionResult(
            _egress.Success(response, ContractsJsonContext.Default.ToolResponseCapabilitiesResult));
    }

    private string ScriptPermission() => _expertSettings?.Invoke().Mode switch
    {
        BIMproxy.Core.Expert.ExpertMode.AskEachTime => ScriptPermissionAsk,
        BIMproxy.Core.Expert.ExpertMode.TrustUntilRevitCloses => ScriptPermissionTrusted,
        _ => ScriptPermissionDisabled,
    };

    private ServerToolExecutionResult ExecuteDescribeTool(ToolDescriptor descriptor, JsonElement arguments)
    {
        DescribeToolRequest request = DeserializeOrThrow(
            arguments,
            ContractsJsonContext.Default.DescribeToolRequest,
            "Invalid arguments for describe_tool.",
            "Pass the tool name in 'tool', for example {\"tool\": \"create_sheet\"}, or several in 'tools', for example {\"tools\": [\"create_view\", \"create_section\"]}.",
            ErrorDetails.Technical());

        bool hasTool = !string.IsNullOrWhiteSpace(request.Tool);
        bool hasTools = request.Tools is not null;
        if (hasTool == hasTools)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Pass exactly one of 'tool' and 'tools'.",
                "Use {\"tool\": \"<name>\"} for one tool or {\"tools\": [\"<name>\", ...]} for several (1 to " + MaxDescribedTools.ToString(CultureInfo.InvariantCulture) + ").",
                ErrorDetails.Technical());
        }

        if (hasTools)
        {
            IReadOnlyList<string> names = request.Tools!;
            if (names.Count is 0 or > MaxDescribedTools)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'tools' must hold 1 to " + MaxDescribedTools.ToString(CultureInfo.InvariantCulture) + " tool names.",
                    "Pass at most " + MaxDescribedTools.ToString(CultureInfo.InvariantCulture) + " names, and call describe_tool again for the others.",
                    ErrorDetails.Technical(("count", names.Count.ToString(CultureInfo.InvariantCulture))));
            }

            var described = new List<DescribeToolResult>(names.Count);
            var unknown = new List<string>();
            foreach (string name in names.Distinct(StringComparer.Ordinal))
            {
                if (TryDescribe(name, request.OutputSchema, out DescribeToolResult? one))
                {
                    described.Add(one);
                }
                else
                {
                    unknown.Add(name ?? string.Empty);
                }
            }

            if (unknown.Count > 0)
            {
                throw UnknownToolsException(unknown);
            }

            return new ServerToolExecutionResult(_egress.Success(
                Envelope<IReadOnlyList<DescribeToolResult>>(described, descriptor),
                ContractsJsonContext.Default.ToolResponseIReadOnlyListDescribeToolResult));
        }

        if (!TryDescribe(request.Tool!, request.OutputSchema, out DescribeToolResult? single))
        {
            throw UnknownToolsException([request.Tool!]);
        }

        return new ServerToolExecutionResult(_egress.Success(
            Envelope(single, descriptor),
            ContractsJsonContext.Default.ToolResponseDescribeToolResult));
    }

    private static ToolResponse<T> Envelope<T>(T data, ToolDescriptor descriptor) =>
        new(data, Document: null, ModelVersion: null, Units: null, UntrustedFields: descriptor.UntrustedFields, Warnings: []);

    private static BimproxyException UnknownToolsException(List<string> unknown) =>
        new(
            ErrorCodes.ToolNotFound,
            unknown.Count == 1 ? "Unknown tool." : "Unknown tools.",
            "Call describe_capabilities to see every tool and its toolset.",
            ErrorDetails.Technical(("tool", string.Join(", ", unknown))));

    private bool TryDescribe(string? name, bool withOutputSchema, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DescribeToolResult? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(name)
            || !_catalog.TryGet(name, out ToolDescriptor target)
            || !_catalog.TryGetProtocolTool(target.Name, out ModelContextProtocol.Protocol.Tool protocolTool))
        {
            return false;
        }

        result = new DescribeToolResult(
            target.Name,
            target.Title,
            target.Toolset,
            FormatRisk(target.Risk),
            target.Annotations,
            target.Description,
            protocolTool.InputSchema,
            OptionalToolGateway.CallWith(target) ?? "unavailable",
            withOutputSchema ? _catalog.GetOutputSchema(target) : null);
        return true;
    }

    /// <summary>First sentence of a description: cut at the first ".</summary>
    internal static string Summarize(string description)
    {
        int end = description.IndexOf(". ", StringComparison.Ordinal);
        string sentence = end < 0 ? description : description.Substring(0, end + 1);
        return sentence.Length <= MaxSummaryLength ? sentence : string.Concat(sentence.AsSpan(0, MaxSummaryLength - 3), "...");
    }

    private async Task<ServerToolExecutionResult> ExecuteListRevitInstancesAsync(
        ToolDescriptor descriptor,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        _ = DeserializeOrThrow(
            arguments,
            ContractsJsonContext.Default.ListRevitInstancesRequest,
            "Invalid arguments for list_revit_instances.",
            "list_revit_instances takes no arguments; pass an empty object {}.",
            ErrorDetails.Technical());

        IReadOnlyList<RevitInstanceInfo> instances = await _gateway.ListInstancesAsync(cancellationToken).ConfigureAwait(false);
        var response = new ToolResponse<Page<RevitInstanceInfo>>(
            new Page<RevitInstanceInfo>(instances, instances.Count, null),
            Document: null,
            ModelVersion: null,
            Units: null,
            UntrustedFields: descriptor.UntrustedFields,
            Warnings: []);

        return new ServerToolExecutionResult(
            _egress.Success(response, ContractsJsonContext.Default.ToolResponsePageRevitInstanceInfo));
    }

    private async Task<ServerToolExecutionResult> ExecuteDescribeRevitApiAsync(
        ToolDescriptor descriptor,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        DescribeRevitApiRequest request;
        try
        {
            request = arguments.Deserialize(ContractsJsonContext.Default.DescribeRevitApiRequest)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "Arguments must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw ArgumentErrors.Describe(ex, arguments, ContractsJsonContext.Default.DescribeRevitApiRequest, DescribeRevitApiTool.Name);
        }

        RevitApiLookup lookup = _apiLookup
            ?? throw new BimproxyException(ErrorCodes.RevitUnavailable, "The Revit API look-up is not available in this server.", "Use the other tools.");
        RevitApiIndex index = await lookup.GetAsync(cancellationToken).ConfigureAwait(false);
        RevitApiAnswer answer = index.Answer(request);
        var response = new ToolResponse<DescribeRevitApiResult>(
            answer.Data,
            Document: null,
            ModelVersion: null,
            Units: null,
            UntrustedFields: descriptor.UntrustedFields,
            Warnings: answer.Warnings);

        return new ServerToolExecutionResult(
            _egress.Success(response, ContractsJsonContext.Default.ToolResponseDescribeRevitApiResult));
    }

    private ToolsetDefinition ResolveToolsetOrThrow(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name) && _catalog.TryGetToolset(name, out ToolsetDefinition definition))
        {
            return definition;
        }

        string valid = FormatOptionalToolsets();
        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Unknown toolset.",
            "Pass a valid toolset name in 'toolset'. Valid optional toolsets: " + valid + ".",
            ErrorDetails.Technical(("toolset", name ?? string.Empty), ("validValues", valid)));
    }

    private T DeserializeOrThrow<T>(
        JsonElement arguments,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        string message,
        string hint,
        IReadOnlyDictionary<string, ModelText>? details = null)
    {
        try
        {
            T? parsed = arguments.Deserialize(typeInfo);
            if (parsed is not null)
            {
                return parsed;
            }
        }
        catch (JsonException)
        {
            // Expected invalid input from the client; mapped to a structured invalid_arguments error below.
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            message,
            hint,
            details ?? ErrorDetails.Technical(("validValues", FormatOptionalToolsets())));
    }

    private string FormatOptionalToolsets() =>
        string.Join(", ", _catalog.Toolsets.Where(t => !t.AlwaysEnabled).Select(t => t.Name));

    private static string FormatRisk(RiskLevel risk) => risk switch
    {
        RiskLevel.Read => "read",
        RiskLevel.View => "view",
        RiskLevel.Write => "write",
        RiskLevel.Destructive => "destructive",
        RiskLevel.Script => "script",
        _ => risk.ToString().ToLowerInvariant(),
    };
}
