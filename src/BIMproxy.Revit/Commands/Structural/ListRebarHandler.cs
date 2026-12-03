// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>list_rebar</c> (structure, Read): rebar sets with host, bar type, count, spacing and total length.</summary>
public sealed class ListRebarHandler : RevitToolHandler<ListRebarRequest, Page<RebarInfo>>
{
    private const int MaxHosts = 200;

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListRebarHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure2Tools.ListRebar;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListRebarRequest> RequestTypeInfo => ContractsJsonContext.Default.ListRebarRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<RebarInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageRebarInfo;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override Page<RebarInfo> Execute(ToolCall<ListRebarRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        HashSet<long>? hosts = toolCall.Request.HostIds is null ? null : Structure2Support.Ids(toolCall.Request.HostIds, "hostIds", MaxHosts).ToHashSet();

        using FilteredElementCollector collector = toolCall.Request.ViewId is { } viewId
            ? new FilteredElementCollector(document, ViewId(document, viewId))
            : new FilteredElementCollector(document);
        List<Rebar> rebars = collector.OfClass(typeof(Rebar)).Cast<Rebar>()
            .Where(r => hosts is null || hosts.Contains(RevitElements.ToInt64(r.GetHostId())))
            .OrderBy(r => RevitElements.ToInt64(r.Id))
            .ToList();

        return Paginator.Paginate(rebars, window, rebar =>
        {
            RebarBarType? barType = document.GetElement(rebar.GetTypeId()) as RebarBarType;
            return new RebarInfo(
                RevitElements.ToRef(rebar),
                Structure2Support.RefOf(document, rebar.GetHostId()),
                barType is null ? null : RevitElements.ToRef(barType),
                _text.Create(barType?.Name ?? string.Empty, DataClass.Technical),
                rebar.Quantity,
                RebarSupport.LayoutName(rebar),
                RebarSupport.SpacingMetres(rebar),
                RebarSupport.TotalLengthMetres(rebar));
        });
    }

    private static ElementId ViewId(Document document, long id)
    {
        if (id > 0 && document.GetElement(new ElementId(id)) is View { IsTemplate: false })
        {
            return new ElementId(id);
        }

        throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of this document.", "Call list_views.");
    }
}
