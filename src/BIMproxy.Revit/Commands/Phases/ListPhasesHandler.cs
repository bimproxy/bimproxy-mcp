// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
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

/// <summary>Handler for <c>list_phases</c>: phases, and on request phase filters and design options.</summary>
public sealed class ListPhasesHandler : RevitToolHandler<ListPhasesRequest, ListPhasesResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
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
    protected override JsonTypeInfo<ToolResponse<ListPhasesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseListPhasesResult;

    /// <inheritdoc />
    protected override ListPhasesResult Execute(ToolCall<ListPhasesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document doc = toolCall.Document.Document;

        List<(Phase Phase, int Sequence)> phases = PhaseReader.ReadInSequenceOrder(doc);

        Page<PhaseInfo> page = Paginator.Paginate(phases, window, item => new PhaseInfo(
            RevitElements.ToRef(item.Phase),
            _text.Create(item.Phase.Name, DataClass.Technical),
            item.Sequence));

        bool first = window.Offset == 0;
        return new ListPhasesResult(
            page.Items,
            page.TotalCount,
            page.NextCursor,
            first && toolCall.Request.IncludePhaseFilters == true ? ReadPhaseFilters(doc) : null,
            first && toolCall.Request.IncludeDesignOptions == true ? ReadDesignOptions(doc) : null);
    }

    private List<PhaseFilterInfo> ReadPhaseFilters(Document doc) =>
        [.. PhaseFilterSupport.ReadFilters(doc).Select(filter =>
        {
            string[] presentation = PhaseFilterSupport.ReadPresentation(filter);
            return new PhaseFilterInfo(
                RevitElements.ToRef(filter),
                _text.Create(filter.Name, DataClass.Technical),
                filter.IsDefault,
                new PhaseFilterPresentation(presentation[0], presentation[1], presentation[2], presentation[3]));
        })];

    private List<DesignOptionSetInfo> ReadDesignOptions(Document doc)
    {
        ElementId active = DesignOption.GetActiveDesignOptionId(doc);
        List<DesignOption> options;
        using (var collector = new FilteredElementCollector(doc))
        {
            options = [.. collector.OfClass(typeof(DesignOption)).Cast<DesignOption>().OrderBy(o => RevitElements.ToInt64(o.Id))];
        }

        // An option names its set through OPTION_SET_ID; a set always holds at least its primary option.
        return [.. options
            .GroupBy(o => o.get_Parameter(BuiltInParameter.OPTION_SET_ID)?.AsElementId() is { } id ? RevitElements.ToInt64(id) : -1L)
            .OrderBy(g => g.Key)
            .Select(group =>
            {
                Element? set = group.Key > 0 ? doc.GetElement(new ElementId(group.Key)) : null;
                return new DesignOptionSetInfo(
                    set is null ? null : RevitElements.ToRef(set),
                    set is null ? null : _text.Create(set.Name, DataClass.Technical),
                    [.. group.Select(o => new DesignOptionInfo(RevitElements.ToRef(o), _text.Create(o.Name, DataClass.Technical), o.IsPrimary, o.Id == active))]);
            })];
    }
}
