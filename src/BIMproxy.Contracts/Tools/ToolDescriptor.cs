// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Contracts.Tools;

/// <summary>
/// Static description of a tool: identity, risk, annotations, input and output contracts.
/// Descriptors are the single source of truth for the MCP tool list and for the generated docs/tools.md.
/// </summary>
public sealed class ToolDescriptor
{
    /// <summary>Initializes a new descriptor. Annotations default to <see cref="ToolAnnotations.DefaultFor"/>.</summary>
    /// <param name="name">MCP tool name, snake_case, unique.</param>
    /// <param name="version">Schema version of the tool. Incremented on any incompatible change.</param>
    /// <param name="toolset">Toolset the tool belongs to (see <see cref="Toolsets"/>).</param>
    /// <param name="risk">Risk level.</param>
    /// <param name="title">Short human-readable title.</param>
    /// <param name="description">Description read by the AI: purpose, inputs, units, limits, side effects, risk.</param>
    /// <param name="requestType">Type of the arguments object.</param>
    /// <param name="resultType">Type of the <c>data</c> member of the response envelope.</param>
    /// <param name="modelFields">JSON paths of the response that carry text read from the Revit file, with their data class.</param>
    /// <param name="typicalResponseSize">Typical size of a response, documented for context budgeting.</param>
    /// <param name="annotations">Explicit annotations; null means the defaults for <paramref name="risk"/>.</param>
    /// <param name="executesInServer">Whether the tool runs inside the MCP server process without calling Revit.</param>
    /// <param name="documentKinds">Kinds of Revit documents accepted by the tool. Defaults to <see cref="DocumentKinds.Project"/>.</param>
    /// <param name="longRunning">Whether the tool may legitimately run for minutes (export, clash detection, batches): the server then uses the long call timeout.</param>
    public ToolDescriptor(
        string name,
        int version,
        string toolset,
        RiskLevel risk,
        string title,
        string description,
        Type requestType,
        Type resultType,
        IReadOnlyList<ModelField> modelFields,
        string typicalResponseSize,
        ToolAnnotations? annotations = null,
        bool executesInServer = false,
        DocumentKinds documentKinds = DocumentKinds.Project,
        bool longRunning = false)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Version = version;
        Toolset = toolset ?? throw new ArgumentNullException(nameof(toolset));
        Risk = risk;
        Title = title ?? throw new ArgumentNullException(nameof(title));
        Description = description ?? throw new ArgumentNullException(nameof(description));
        RequestType = requestType ?? throw new ArgumentNullException(nameof(requestType));
        ResultType = resultType ?? throw new ArgumentNullException(nameof(resultType));
        ModelFields = modelFields ?? throw new ArgumentNullException(nameof(modelFields));
        UntrustedFields = modelFields.Select(f => f.Path).ToArray();
        TypicalResponseSize = typicalResponseSize ?? throw new ArgumentNullException(nameof(typicalResponseSize));
        Annotations = annotations ?? ToolAnnotations.DefaultFor(risk);
        ExecutesInServer = executesInServer;
        DocumentKinds = documentKinds;
        LongRunning = longRunning;
    }

    /// <summary>Gets the MCP tool name.</summary>
    public string Name { get; }

    /// <summary>Gets the schema version of the tool.</summary>
    public int Version { get; }

    /// <summary>Gets the toolset name.</summary>
    public string Toolset { get; }

    /// <summary>Gets the risk level.</summary>
    public RiskLevel Risk { get; }

    /// <summary>Gets the short title.</summary>
    public string Title { get; }

    /// <summary>Gets the description read by the AI.</summary>
    public string Description { get; }

    /// <summary>Gets the type of the arguments object.</summary>
    public Type RequestType { get; }

    /// <summary>Gets the type of the <c>data</c> member of the response envelope.</summary>
    public Type ResultType { get; }

    /// <summary>Gets the fields of the response that carry text read from the Revit file, with their data class.</summary>
    public IReadOnlyList<ModelField> ModelFields { get; }

    /// <summary>Gets the JSON paths of <see cref="ModelFields"/>, as listed in the <c>untrustedFields</c> of every response.</summary>
    public IReadOnlyList<string> UntrustedFields { get; }

    /// <summary>Gets the documented typical response size.</summary>
    public string TypicalResponseSize { get; }

    /// <summary>Gets the MCP annotations.</summary>
    public ToolAnnotations Annotations { get; }

    /// <summary>Gets a value indicating whether the tool runs inside the MCP server process without IPC to Revit.</summary>
    public bool ExecutesInServer { get; }

    /// <summary>Gets the kinds of Revit documents this tool accepts.</summary>
    public DocumentKinds DocumentKinds { get; }

    /// <summary>Gets a value indicating whether the tool may legitimately run for minutes and gets the long call timeout.</summary>
    public bool LongRunning { get; }
}

/// <summary>Kinds of Revit documents a tool can operate on.</summary>
[Flags]
public enum DocumentKinds
{
    /// <summary>No Revit document.</summary>
    None = 0,

    /// <summary>A Revit project document (<c>.rvt</c>).</summary>
    Project = 1 << 0,

    /// <summary>A Revit family document (<c>.rfa</c>).</summary>
    Family = 1 << 1,

    /// <summary>Both project and family documents.</summary>
    Any = Project | Family,
}

/// <summary>A response field carrying model text, and its data class (drives anonymization).</summary>
/// <param name="Path">JSON path, e.g. <c>data.items[].name</c>.</param>
/// <param name="Class">Data class of the values at this path.</param>
public sealed record ModelField(string Path, DataClass Class);
