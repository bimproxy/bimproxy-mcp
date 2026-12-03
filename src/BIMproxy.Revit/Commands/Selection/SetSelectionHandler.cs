// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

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
using BIMproxy.Contracts.Tools.Selection;
using BIMproxy.Core.Errors;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Selection;

/// <summary>
/// <c>set_selection</c>: replaces the user's current selection in the active UI document after validating
/// every supplied id. Never modifies the model and never opens a transaction.
/// </summary>
public sealed class SetSelectionHandler : RevitToolHandler<SetSelectionRequest, SetSelectionResult>
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public SetSelectionHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SetSelectionTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetSelectionRequest> RequestTypeInfo => ContractsJsonContext.Default.SetSelectionRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<SetSelectionResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseSetSelectionResult;

    /// <inheritdoc />
    protected override SetSelectionResult Execute(ToolCall<SetSelectionRequest> toolCall)
    {
        if (!toolCall.Document.Reference.IsActive)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Selection can only be changed on the active UI document.",
                "Omit 'documentId' or activate the target document in Revit first.");
        }

        IReadOnlyList<long> ids = toolCall.Request.Ids
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' is required.",
                "Pass an array of 0 to 1000 element ids (pass [] to clear the selection).");

        if (ids.Count > SetSelectionTool.MaxSelectionItems)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'ids' cannot contain more than {0} elements.", SetSelectionTool.MaxSelectionItems),
                "Select at most 1000 elements at a time.");
        }

        Document doc = toolCall.Document.Document;
        var validIds = new List<ElementId>(ids.Count);
        var selectedRefs = new List<ElementRef>(ids.Count);
        var seenValid = new HashSet<long>();
        var invalidIds = new List<long>();
        var seenInvalid = new HashSet<long>();

        foreach (long id in ids)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            if (id <= 0)
            {
                if (seenInvalid.Add(id))
                {
                    invalidIds.Add(id);
                }

                continue;
            }

            var elementId = new ElementId(id);
            Element? element = doc.GetElement(elementId);
            if (element is null)
            {
                if (seenInvalid.Add(id))
                {
                    invalidIds.Add(id);
                }

                continue;
            }

            if (seenValid.Add(id))
            {
                validIds.Add(elementId);
                selectedRefs.Add(RevitElements.ToRef(element));
            }
        }

        if (invalidIds.Count > 0)
        {
            string formatted = string.Join(", ", invalidIds.Select(i => i.ToString(CultureInfo.InvariantCulture)));
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "One or more element ids do not exist in the target document; selection was not changed.",
                "Remove the invalid ids listed in 'details.invalidIds' (verify ids with 'get_element') and retry.",
                ErrorDetails.Technical(("invalidIds", formatted)));
        }

        var uiDoc = new UIDocument(doc);
        try
        {
            uiDoc.Selection.SetElementIds(validIds);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(
                ErrorCodes.RevitBusy,
                "Revit cannot change the selection in its current UI state.",
                "Wait for the active Revit UI interaction to finish and retry.");
        }

        toolCall.RecordLiveViewHighlight(LiveViewSelector.SelectForRead(Descriptor.Name, selectedRefs));
        return new SetSelectionResult(uiDoc.Selection.GetElementIds().Count);
    }
}
