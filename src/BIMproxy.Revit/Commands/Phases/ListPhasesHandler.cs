// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Phases;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Phases;

/// <summary>Handler for <c>list_phases</c>.</summary>
public sealed class ListPhasesHandler : RevitToolHandler<ListPhasesRequest, Page<PhaseInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListPhasesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListPhasesTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListPhasesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListPhasesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<PhaseInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePagePhaseInfo;

    /// <inheritdoc />
    protected override Page<PhaseInfo> Execute(ToolCall<ListPhasesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document doc = toolCall.Document.Document;

        List<(Phase Phase, int Sequence)> phases = PhaseReader.ReadInSequenceOrder(doc);

        return Paginator.Paginate(phases, window, item => new PhaseInfo(
            RevitElements.ToRef(item.Phase),
            _text.Create(item.Phase.Name, DataClass.Technical),
            item.Sequence));
    }
}
