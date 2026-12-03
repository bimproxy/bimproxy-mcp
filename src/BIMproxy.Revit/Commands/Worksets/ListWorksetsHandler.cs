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
using BIMproxy.Contracts.Tools.Worksets;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Worksets;

/// <summary>Handler for <c>list_worksets</c>.</summary>
public sealed class ListWorksetsHandler : RevitToolHandler<ListWorksetsRequest, Page<WorksetInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListWorksetsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListWorksetsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListWorksetsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListWorksetsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<WorksetInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageWorksetInfo;

    /// <inheritdoc />
    protected override Page<WorksetInfo> Execute(ToolCall<ListWorksetsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document doc = toolCall.Document.Document;

        if (!doc.IsWorkshared)
        {
            toolCall.Warn("not_workshared", "This document is not workshared: it has no worksets.");
            return new Page<WorksetInfo>([], 0, null);
        }

        List<Workset> worksets = WorksetReader.ReadSortedUserWorksets(doc);

        return Paginator.Paginate(worksets, window, workset => new WorksetInfo(
            workset.Id.IntegerValue,
            workset.UniqueId.ToString(),
            _text.Create(workset.Name, DataClass.Technical),
            workset.IsOpen,
            workset.IsEditable,
            workset.IsDefaultWorkset,
            _text.Create(workset.Owner, DataClass.Person)));
    }
}
