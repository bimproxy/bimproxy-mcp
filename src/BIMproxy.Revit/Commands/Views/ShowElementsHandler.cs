// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Errors;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>
/// <c>show_elements</c> (views, View risk): brings elements into frame in the Revit window and selects them, optionally
/// opening a view first (or only opening a view when no element is given). Never modifies the model, never opens a transaction or a dialog.
/// </summary>
public sealed class ShowElementsHandler : RevitToolHandler<ShowElementsRequest, ShowElementsResult>
{
    private const int MaxElements = 1000;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public ShowElementsHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewSetupTools.ShowElements;

    /// <inheritdoc />
    protected override JsonTypeInfo<ShowElementsRequest> RequestTypeInfo => ContractsJsonContext.Default.ShowElementsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ShowElementsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseShowElementsResult;

    /// <inheritdoc />
    protected override ShowElementsResult Execute(ToolCall<ShowElementsRequest> toolCall)
    {
        if (!toolCall.Document.Reference.IsActive)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Elements can only be shown in the active Revit document.",
                "Omit 'documentId' or activate the target document in Revit first.");
        }

        ShowElementsRequest request = toolCall.Request;
        IReadOnlyList<long> requested = request.ElementIds ?? [];
        if (requested.Count > MaxElements || (requested.Count == 0 && request.ViewId is null))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'elementIds' must hold 1 to 1000 ids, or be omitted together with a 'viewId' to only open that view.",
                "Pass element ids from query_elements, or pass 'viewId' alone to open a view.");
        }

        Document document = toolCall.Document.Document;
        var uiDocument = new UIDocument(document);
        if (requested.Count == 0)
        {
            return ActivateOnly(uiDocument, ViewWriteHelpers.ResolveView(document, request.ViewId!.Value, allowTemplates: false));
        }

        View view = request.ViewId is { } viewId
            ? ViewWriteHelpers.ResolveView(document, viewId, allowTemplates: false)
            : uiDocument.ActiveView;

        var ids = new List<ElementId>(requested.Count);
        var refs = new List<ElementRef>(requested.Count);
        var seen = new HashSet<long>();
        var unknown = new List<long>();
        foreach (long id in requested)
        {
            if (!seen.Add(id))
            {
                continue;
            }

            Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
            if (element is null)
            {
                unknown.Add(id);
                continue;
            }

            ids.Add(element.Id);
            refs.Add(RevitElements.ToRef(element));
        }

        if (unknown.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "One or more element ids do not exist in the document; nothing was shown.",
                "Remove the ids listed in 'details.invalidIds' (verify ids with 'get_element') and retry.",
                ErrorDetails.Technical(("invalidIds", Join(unknown))));
        }

        // ElementIdSetFilter: since Revit 2021.
        using var collector = new FilteredElementCollector(document, view.Id);
        var visible = new HashSet<long>(collector.WherePasses(new ElementIdSetFilter(ids)).ToElementIds().Select(RevitElements.ToInt64));
        List<long> hidden = ids.Select(RevitElements.ToInt64).Where(id => !visible.Contains(id)).ToList();
        if (hidden.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Some elements are not visible in that view; nothing was shown.",
                "Choose a view where they appear (a plan of their level, a 3D view) with 'viewId', or remove them from 'elementIds'.",
                ErrorDetails.Technical(("notVisibleIds", Join(hidden)), ("viewId", RevitElements.ToInt64(view.Id).ToString(CultureInfo.InvariantCulture))));
        }

        bool select = request.Select ?? true;
        View previousView = uiDocument.ActiveView;
        try
        {
            if (uiDocument.ActiveView.Id != view.Id)
            {
                // UIDocument.ActiveView setter: since Revit 2012; needs no open transaction.
                uiDocument.ActiveView = view;
            }

            // UIDocument.ShowElements(ICollection<ElementId>): zooms the active view to fit the elements.
            uiDocument.ShowElements(ids);
            if (select)
            {
                uiDocument.Selection.SetElementIds(ids);
            }
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            _ = TryRestoreView(uiDocument, previousView);
            throw new BimproxyException(
                ErrorCodes.RevitBusy,
                "Revit cannot change the screen in its current UI state.",
                "Wait for the active Revit UI interaction to finish and retry.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            _ = TryRestoreView(uiDocument, previousView);
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit cannot open this view in its window.",
                "Choose another view, or open it in Revit first.",
                ex);
        }

        toolCall.RecordLiveViewHighlight(LiveViewSelector.SelectForRead(Descriptor.Name, refs));
        return new ShowElementsResult(RevitElements.ToRef(view), ids.Count, select);
    }

    private static ShowElementsResult ActivateOnly(UIDocument uiDocument, View view)
    {
        try
        {
            if (uiDocument.ActiveView.Id != view.Id)
            {
                // UIDocument.ActiveView setter: since Revit 2012; needs no open transaction.
                uiDocument.ActiveView = view;
            }
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitBusy,
                "Revit cannot change the screen in its current UI state.",
                "Wait for the active Revit UI interaction to finish and retry.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit cannot open this view in its window.",
                "Choose another view, or open it in Revit first.",
                ex);
        }

        return new ShowElementsResult(RevitElements.ToRef(view), 0, false);
    }

    private static bool TryRestoreView(UIDocument uiDocument, View previousView)
    {
        // Best effort: the original failure is what the caller must see.
        try
        {
            if (uiDocument.ActiveView.Id != previousView.Id)
            {
                uiDocument.ActiveView = previousView;
            }

            return true;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.InvalidOperationException or Autodesk.Revit.Exceptions.ArgumentException)
        {
            return false;
        }
    }

    private static string Join(IEnumerable<long> ids) => string.Join(", ", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)));
}
