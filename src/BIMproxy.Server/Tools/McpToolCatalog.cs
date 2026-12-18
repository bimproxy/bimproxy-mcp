// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tools;

/// <summary>
/// The MCP view of <see cref="ToolCatalog"/>: protocol tool definitions and toolset metadata, built once at
/// startup.
/// </summary>
internal sealed class McpToolCatalog
{
    private static readonly HashSet<string> StandardWriteArguments = new(StringComparer.Ordinal) { "onWarning", "acceptWarnings" };

    private readonly FrozenDictionary<string, ToolDescriptor> _byName;
    private readonly FrozenDictionary<string, ToolsetDefinition> _toolsetsByName;
    private readonly FrozenDictionary<string, IReadOnlyList<ToolDescriptor>> _descriptorsByToolset;
    private readonly FrozenDictionary<string, Tool> _protocolByName;
    private readonly List<(ToolDescriptor Descriptor, Tool Listed)> _listedEntries;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.Json.JsonElement> _outputSchemas = new(StringComparer.Ordinal);

    public McpToolCatalog()
        : this(ToolCatalog.All, Contracts.Tools.Toolsets.All)
    {
    }

    public McpToolCatalog(IReadOnlyList<ToolDescriptor> descriptors, IReadOnlyList<ToolsetDefinition>? toolsets = null)
    {
        ArgumentNullException.ThrowIfNull(descriptors);

        var toolsetList = new List<ToolsetDefinition>(toolsets ?? Contracts.Tools.Toolsets.All);
        var toolsetsByName = new Dictionary<string, ToolsetDefinition>(toolsetList.Count, StringComparer.Ordinal);
        foreach (ToolsetDefinition definition in toolsetList)
        {
            toolsetsByName.Add(definition.Name, definition);
        }

        var tools = new List<Tool>(descriptors.Count);
        var listedEntries = new List<(ToolDescriptor Descriptor, Tool Listed)>(descriptors.Count);
        var byName = new Dictionary<string, ToolDescriptor>(descriptors.Count, StringComparer.Ordinal);
        var grouped = new Dictionary<string, List<ToolDescriptor>>(StringComparer.Ordinal);
        foreach (ToolsetDefinition definition in toolsetList)
        {
            grouped[definition.Name] = [];
        }

        foreach (ToolDescriptor descriptor in descriptors)
        {
            if (!toolsetsByName.ContainsKey(descriptor.Toolset))
            {
                var custom = new ToolsetDefinition(
                    descriptor.Toolset,
                    "Additional toolset.",
                    AlwaysEnabled: string.Equals(descriptor.Toolset, Contracts.Tools.Toolsets.Core, StringComparison.Ordinal));
                toolsetList.Add(custom);
                toolsetsByName.Add(custom.Name, custom);
                grouped[custom.Name] = [];
            }

            byName.Add(descriptor.Name, descriptor);
            grouped[descriptor.Toolset].Add(descriptor);

            (System.Text.Json.JsonElement fullSchema, System.Text.Json.JsonElement listedSchema, IReadOnlyList<string> omitted) =
                ToolSchemaBuilder.BuildInputSchemas(descriptor);
            Tool protocolTool = CreateTool(descriptor, descriptor.Description, fullSchema);
            Tool listedTool = omitted.Count == 0
                ? protocolTool
                : CreateTool(
                    descriptor,

                    // The standard write arguments (onWarning, acceptWarnings) are on every write tool: no sentence for them alone.
                    omitted.All(static name => StandardWriteArguments.Contains(name))
                        ? descriptor.Description
                        : descriptor.Description + " " + ToolSchemaBuilder.MoreArgumentsSentence,
                    listedSchema);

            tools.Add(protocolTool);
            listedEntries.Add((descriptor, listedTool));
        }

        Tools = tools;
        Descriptors = descriptors;
        Toolsets = toolsetList;
        _listedEntries = listedEntries;
        _byName = byName.ToFrozenDictionary(StringComparer.Ordinal);
        _protocolByName = tools.ToFrozenDictionary(static tool => tool.Name, StringComparer.Ordinal);
        _toolsetsByName = toolsetsByName.ToFrozenDictionary(StringComparer.Ordinal);
        _descriptorsByToolset = grouped.ToFrozenDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<ToolDescriptor>)pair.Value,
            StringComparer.Ordinal);
    }

    /// <summary>
    /// Gets the full protocol definition of every tool (full input schema, as returned by <c>describe_tool</c>).
    /// </summary>
    public IReadOnlyList<Tool> Tools { get; }

    public IReadOnlyList<ToolDescriptor> Descriptors { get; }

    public IReadOnlyList<ToolsetDefinition> Toolsets { get; }

    public bool TryGet(string name, out ToolDescriptor descriptor) => _byName.TryGetValue(name, out descriptor!);

    /// <summary>Returns the protocol definition (with input schema) of a tool, whatever its toolset.</summary>
    public bool TryGetProtocolTool(string name, out Tool tool) => _protocolByName.TryGetValue(name, out tool!);

    public bool TryGetToolset(string name, out ToolsetDefinition definition) => _toolsetsByName.TryGetValue(name, out definition!);

    /// <summary>Returns the JSON schema of the response <c>data</c> of a tool, built on first use (ADR 0030 §4).</summary>
    public System.Text.Json.JsonElement GetOutputSchema(ToolDescriptor descriptor) =>
        _outputSchemas.GetOrAdd(descriptor.Name, _ => ToolSchemaBuilder.BuildOutputSchema(descriptor));

    public IReadOnlyList<ToolDescriptor> GetDescriptorsForToolset(string toolset) =>
        _descriptorsByToolset.TryGetValue(toolset, out IReadOnlyList<ToolDescriptor>? list) ? list : [];

    /// <summary>Returns the tools listed by <c>tools/list</c>.</summary>
    public IReadOnlyList<Tool> GetListedTools()
    {
        var visible = new List<Tool>(_listedEntries.Count);
        foreach ((ToolDescriptor descriptor, Tool tool) in _listedEntries)
        {
            if (ToolsetSessionState.IsEnabled(descriptor.Toolset))
            {
                visible.Add(tool);
            }
        }

        return visible;
    }

    private static Tool CreateTool(ToolDescriptor descriptor, string description, System.Text.Json.JsonElement inputSchema) => new()
    {
        Name = descriptor.Name,
        Title = descriptor.Title,
        Description = description,
        InputSchema = inputSchema,
        Annotations = new ModelContextProtocol.Protocol.ToolAnnotations
        {
            Title = descriptor.Title,
            ReadOnlyHint = descriptor.Annotations.ReadOnly,
            DestructiveHint = descriptor.Annotations.Destructive,
            IdempotentHint = descriptor.Annotations.Idempotent,
            OpenWorldHint = descriptor.Annotations.OpenWorld,
        },
    };
}
