// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>list_fill_patterns</c> (annotation, Read): the fill patterns of the document.</summary>
public sealed class ListFillPatternsHandler : RevitToolHandler<ListFillPatternsRequest, Page<FillPatternInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ListFillPatternsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => FillPatternTools.ListFillPatterns;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListFillPatternsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListFillPatternsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<FillPatternInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageFillPatternInfo;

    /// <inheritdoc />
    protected override Page<FillPatternInfo> Execute(ToolCall<ListFillPatternsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        ListFillPatternsRequest request = toolCall.Request;

        // Matched on the name as the AI sees it (aliases): a piece of a hidden value matches nothing.
        List<(FillPatternElement Element, FillPattern Pattern)> patterns = [.. FillPatternSupport.ReadAll(document)
            .Where(p => request.Target is null || FillPatternSupport.TargetName(p.Pattern.Target) == request.Target)
            .Where(p => string.IsNullOrWhiteSpace(request.NameContains) || TextOracleGuard.VisibleContains(toolCall.Egress, p.Pattern.Name, request.NameContains))];

        Dictionary<long, FillPatternUsage>? usage = request.IncludeUsage == true ? FillPatternSupport.CountUsage(document) : null;
        return Paginator.Paginate(patterns, window, p => FillPatternSupport.ToInfo(
            p.Element,
            p.Pattern,
            request.IncludeGrids == true,
            usage is null ? null : usage.TryGetValue(RevitElements.ToInt64(p.Element.Id), out FillPatternUsage? found) ? found : new FillPatternUsage(0, 0),
            _text));
    }
}
