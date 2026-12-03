// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Handler for <c>list_views</c>.</summary>
public sealed class ListViewsHandler : RevitToolHandler<ListViewsRequest, Page<ViewInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListViewsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListViewsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListViewsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListViewsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<ViewInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageViewInfo;

    /// <inheritdoc />
    protected override Page<ViewInfo> Execute(ToolCall<ListViewsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        ViewType? requestedType = ParseViewType(toolCall.Request.ViewType);
        Document doc = toolCall.Document.Document;

        bool templatesOnly = toolCall.Request.TemplatesOnly;
        List<View> views = ViewReader.ReadSupportedViews(doc, toolCall.Request.IncludeTemplates || templatesOnly, requestedType)
            .Where(view => !templatesOnly || view.IsTemplate)
            .OrderBy(view => view.ViewType.ToString(), StringComparer.Ordinal)
            .ThenBy(view => view.Name, StringComparer.Ordinal)
            .ThenBy(view => RevitElements.ToInt64(view.Id))
            .ToList();

        return Paginator.Paginate(views, window, view => new ViewInfo(
            RevitElements.ToRef(view),
            _text.Create(view.Name, DataClass.Technical),
            view.ViewType.ToString(),
            view.IsTemplate,
            view.GenLevel is { } level ? RevitElements.ToRef(level) : null,
            GetScale(view)));
    }

    private static ViewType? ParseViewType(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        if (ViewReader.AllowedViewTypes.TryGetValue(raw, out ViewType parsed))
        {
            return parsed;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'viewType' is not a supported Revit ViewType name.",
            "Pass one of the values listed in 'details.validValues' (case-insensitive), or omit 'viewType'. Use 'list_sheets' for drawing sheets.",
            ErrorDetails.Technical(("validValues", ViewReader.ValidViewTypesList)));
    }

    private static int? GetScale(View view)
    {
        // View3D.IsPerspective throws on a view template: check IsTemplate first.
        if (view is ViewSchedule || view is View3D { IsTemplate: false, IsPerspective: true })
        {
            return null;
        }

        if (view.get_Parameter(BuiltInParameter.VIEW_SCALE) is null)
        {
            return null;
        }

        int scale = view.Scale;
        return scale > 0 ? scale : null;
    }
}
