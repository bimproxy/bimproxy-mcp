// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Selection;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Selection;

/// <summary>
/// <c>get_selection</c>: returns the user's current selection in the active Revit UI document,
/// ordered by element id, capped at 1000 elements, paginated, with the total selection count.
/// </summary>
public sealed class GetSelectionHandler : RevitToolHandler<GetSelectionRequest, SelectionResult>
{
    private readonly Paginator _paginator;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    public GetSelectionHandler(ToolHandlerServices services, Paginator paginator)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetSelectionTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetSelectionRequest> RequestTypeInfo => ContractsJsonContext.Default.GetSelectionRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<SelectionResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseSelectionResult;

    /// <inheritdoc />
    protected override SelectionResult Execute(ToolCall<GetSelectionRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        if (!toolCall.Document.Reference.IsActive)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Selection can only be read from the active UI document.",
                "Omit 'documentId' or activate the target document in Revit first.");
        }

        Document doc = toolCall.Document.Document;
        var uiDoc = new UIDocument(doc);
        ICollection<ElementId> rawIds = uiDoc.Selection.GetElementIds();
        int totalCount = rawIds.Count;

        var sortedIds = new List<ElementId>(rawIds);
        sortedIds.Sort(static (a, b) => RevitElements.ToInt64(a).CompareTo(RevitElements.ToInt64(b)));

        if (sortedIds.Count > GetSelectionTool.MaxSelectionItems)
        {
            sortedIds.RemoveRange(GetSelectionTool.MaxSelectionItems, sortedIds.Count - GetSelectionTool.MaxSelectionItems);
            toolCall.Warn(
                "selection_truncated",
                "Current selection exceeds 1000 elements; only the first 1000 elements (ordered by id) are returned.");
        }

        Page<ElementRef> page = Paginator.Paginate(sortedIds, window, id =>
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            Element? element = doc.GetElement(id);
            return element is not null
                ? RevitElements.ToRef(element)
                : new ElementRef(RevitElements.ToInt64(id), string.Empty);
        });

        return new SelectionResult(page.Items, totalCount, page.NextCursor);
    }
}
