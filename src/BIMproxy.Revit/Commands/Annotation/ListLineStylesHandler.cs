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
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>list_line_styles</c> (annotation, Read): the line styles and, on request.</summary>
public sealed class ListLineStylesHandler : RevitToolHandler<ListLineStylesRequest, ListLineStylesResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    public ListLineStylesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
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

        bool byCategory = !string.IsNullOrWhiteSpace(toolCall.Request.Category);
        List<LineStyleSupport.LineStyle> styles = byCategory ? LineStyleSupport.ReadObjectStyles(ResolveCategory(document, toolCall.Request.Category!)) : LineStyleSupport.ReadStyles(document);
        Dictionary<long, int>? usage = byCategory || toolCall.Request.IncludeUsage == false ? null : LineStyleSupport.CountUsage(document);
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

    private Category ResolveCategory(Document document, string name)
    {
        BuiltInCategory builtIn = _categories.ResolveOrThrow(name.Trim());
        return Category.GetCategory(document, builtIn) is { CategoryType: CategoryType.Model or CategoryType.Annotation } category
            ? category
            : throw new BimproxyException(ErrorCodes.InvalidArguments, "Only model and annotation categories have object styles.", "Pick a category listed in Manage > Object Styles.");
    }
}
