// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>list_structural_loads</c> (structure, Read): loads, load cases, natures and combinations.</summary>
public sealed class ListStructuralLoadsHandler : RevitToolHandler<ListStructuralLoadsRequest, StructuralLoadsResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListStructuralLoadsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure2Tools.ListStructuralLoads;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListStructuralLoadsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListStructuralLoadsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<StructuralLoadsResult>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseStructuralLoadsResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override StructuralLoadsResult Execute(ToolCall<ListStructuralLoadsRequest> toolCall) =>
        StructuralLoadReading.List(_text, toolCall.Document.Document, _paginator.GetWindow(toolCall.Request));
}
