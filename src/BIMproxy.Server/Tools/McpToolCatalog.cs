// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using BIMproxy.Contracts.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tools;

/// <summary>The MCP view of <see cref="ToolCatalog"/>: protocol tool definitions and toolset metadata, built once at startup.</summary>
internal sealed class McpToolCatalog
{
    private readonly FrozenDictionary<string, ToolDescriptor> _byName;
    private readonly FrozenDictionary<string, ToolsetDefinition> _toolsetsByName;
    private readonly FrozenDictionary<string, IReadOnlyList<ToolDescriptor>> _descriptorsByToolset;
    private readonly FrozenDictionary<string, Tool> _protocolByName;
    private readonly List<(ToolDescriptor Descriptor, Tool Tool)> _entries;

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
        var entries = new List<(ToolDescriptor Descriptor, Tool Tool)>(descriptors.Count);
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

            var protocolTool = new Tool
            {
                Name = descriptor.Name,
                Title = descriptor.Title,
                Description = descriptor.Description,
                InputSchema = ToolSchemaBuilder.BuildInputSchema(descriptor),
                Annotations = new ModelContextProtocol.Protocol.ToolAnnotations
                {
                    Title = descriptor.Title,
                    ReadOnlyHint = descriptor.Annotations.ReadOnly,
                    DestructiveHint = descriptor.Annotations.Destructive,
                    IdempotentHint = descriptor.Annotations.Idempotent,
                    OpenWorldHint = descriptor.Annotations.OpenWorld,
                },
            };

            tools.Add(protocolTool);
            entries.Add((descriptor, protocolTool));
        }

        Tools = tools;
        Descriptors = descriptors;
        Toolsets = toolsetList;
        _entries = entries;
        _byName = byName.ToFrozenDictionary(StringComparer.Ordinal);
        _protocolByName = entries.ToFrozenDictionary(static entry => entry.Descriptor.Name, static entry => entry.Tool, StringComparer.Ordinal);
        _toolsetsByName = toolsetsByName.ToFrozenDictionary(StringComparer.Ordinal);
        _descriptorsByToolset = grouped.ToFrozenDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<ToolDescriptor>)pair.Value,
            StringComparer.Ordinal);
    }

    public IReadOnlyList<Tool> Tools { get; }

    public IReadOnlyList<ToolDescriptor> Descriptors { get; }

    public IReadOnlyList<ToolsetDefinition> Toolsets { get; }

    public bool TryGet(string name, out ToolDescriptor descriptor) => _byName.TryGetValue(name, out descriptor!);

    /// <summary>Returns the protocol definition (with input schema) of a tool, whatever its toolset.</summary>
    public bool TryGetProtocolTool(string name, out Tool tool) => _protocolByName.TryGetValue(name, out tool!);

    public bool TryGetToolset(string name, out ToolsetDefinition definition) => _toolsetsByName.TryGetValue(name, out definition!);

    public IReadOnlyList<ToolDescriptor> GetDescriptorsForToolset(string toolset) =>
        _descriptorsByToolset.TryGetValue(toolset, out IReadOnlyList<ToolDescriptor>? list) ? list : [];

    /// <summary>Returns the tools listed by <c>tools/list</c>: the core toolset only (ADR 0022). Other tools go through the gateway.</summary>
    public IReadOnlyList<Tool> GetListedTools()
    {
        var visible = new List<Tool>(_entries.Count);
        foreach ((ToolDescriptor descriptor, Tool tool) in _entries)
        {
            if (ToolsetSessionState.IsEnabled(descriptor.Toolset))
            {
                visible.Add(tool);
            }
        }

        return visible;
    }
}
