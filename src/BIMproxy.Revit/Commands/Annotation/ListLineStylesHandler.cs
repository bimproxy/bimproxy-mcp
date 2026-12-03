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
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>list_line_styles</c> (annotation, Read): the line styles and, on request, the line patterns.</summary>
public sealed class ListLineStylesHandler : RevitToolHandler<ListLineStylesRequest, ListLineStylesResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListLineStylesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => LineStyleTools.ListLineStyles;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListLineStylesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListLineStylesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ListLineStylesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseListLineStylesResult;

    /// <inheritdoc />
    protected override ListLineStylesResult Execute(ToolCall<ListLineStylesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;

        List<LineStyleSupport.LineStyle> styles = LineStyleSupport.ReadStyles(document);
        Dictionary<long, int>? usage = toolCall.Request.IncludeUsage == false ? null : LineStyleSupport.CountUsage(document);
        Page<LineStyleInfo> page = Paginator.Paginate(styles, window, style => LineStyleSupport.ToInfo(document, style, usage, _text));

        List<LinePatternInfo>? patterns = null;
        if (toolCall.Request.IncludePatterns == true && window.Offset == 0)
        {
            patterns = [.. LineStyleSupport.ReadPatterns(document).Select(pattern => new LinePatternInfo(
                RevitElements.ToRef(pattern),
                _text.Create(pattern.Name, DataClass.Technical),
                LineStyleSupport.ReadSegments(pattern)))];
        }

        return new ListLineStylesResult(page.Items, page.TotalCount, page.NextCursor, patterns);
    }
}
