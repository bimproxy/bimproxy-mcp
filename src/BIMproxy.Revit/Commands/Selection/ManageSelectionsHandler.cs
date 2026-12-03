// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Selection;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Selection;

/// <summary>
/// Handler for <c>manage_selections</c> (toolset documents, Write): saved selections are Revit selection filters
/// (<c>SelectionFilterElement</c>). <c>save</c> creates one (undone by deleting it), <c>load</c> only changes the UI selection,
/// <c>delete</c> always needs confirmation and cannot be restored.
/// </summary>
public sealed class ManageSelectionsHandler : RevitWriteHandler<ManageSelectionsRequest, ManageSelectionsResult>
{
    private const int MaxNameLength = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ManageSelectionsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManageSelectionsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageSelectionsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageSelectionsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageSelectionsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageSelectionsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageSelectionsRequest> context)
    {
        ManageSelectionsRequest request = context.Request;
        Document document = context.Document.Document;
        switch (request.Operation)
        {
            case SelectionOperations.List:
                return new WritePlan(0, 0, 0, DeletedElementKinds.None, "List saved selections.");

            case SelectionOperations.Save:
                _ = ValidateIds(document, request);
                EnsureNewName(document, RequireName(request));
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Save a selection.");

            case SelectionOperations.Load:
                RequireActive(context);
                _ = ExistingIds(FindSelection(document, RequireName(request)));
                return new WritePlan(0, 0, 0, DeletedElementKinds.None, "Select the saved selection in Revit.");

            case SelectionOperations.Delete:
                SelectionFilterElement target = FindSelection(document, RequireName(request));
                int usedBy = ViewsUsing(document, target.Id);
                return new WritePlan(
                    0,
                    0,
                    1,
                    DeletedElementKinds.None,
                    usedBy == 0
                        ? "Delete a saved selection."
                        : string.Format(CultureInfo.InvariantCulture, "Delete a saved selection used as a filter by {0} view(s).", usedBy),
                    AlwaysConfirm: true);

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'list', 'save', 'load' or 'delete'.");
        }
    }

    /// <inheritdoc />
    protected override ManageSelectionsResult Apply(WriteContext<ManageSelectionsRequest> context)
    {
        ManageSelectionsRequest request = context.Request;
        Document document = context.Document.Document;
        switch (request.Operation)
        {
            case SelectionOperations.List:
                return new ManageSelectionsResult(request.Operation, AllSelections(document).Select(s => Describe(s)).ToList(), 0);

            case SelectionOperations.Save:
                {
                    List<ElementId> ids = ValidateIds(document, request);
                    string name = EnsureNewName(document, RequireName(request));
                    if (context.IsDryRun)
                    {
                        return new ManageSelectionsResult(request.Operation, [], 0);
                    }

                    SelectionFilterElement created = context.Transaction("BIMproxy: save selection", () =>
                    {
                        // SelectionFilterElement.Create(Document, string) and SetElementIds: since Revit 2013.
                        SelectionFilterElement filter = SelectionFilterElement.Create(document, name);
                        filter.SetElementIds(ids);
                        return filter;
                    });
                    context.RecordCreated(created);
                    return new ManageSelectionsResult(request.Operation, [Describe(created)], 0);
                }

            case SelectionOperations.Load:
                {
                    SelectionFilterElement filter = FindSelection(document, RequireName(request));
                    List<ElementId> ids = ExistingIds(filter);
                    if (context.IsDryRun)
                    {
                        return new ManageSelectionsResult(request.Operation, [Describe(filter)], ids.Count);
                    }

                    RequireActive(context);
                    try
                    {
                        new UIDocument(document).Selection.SetElementIds(ids);
                    }
                    catch (Autodesk.Revit.Exceptions.InvalidOperationException)
                    {
                        throw new BimproxyException(
                            ErrorCodes.RevitBusy,
                            "Revit cannot change the selection in its current UI state.",
                            "Wait for the active Revit UI interaction to finish and retry.");
                    }

                    return new ManageSelectionsResult(request.Operation, [Describe(filter)], ids.Count);
                }

            case SelectionOperations.Delete:
                {
                    SelectionFilterElement filter = FindSelection(document, RequireName(request));
                    SavedSelectionInfo info = Describe(filter);
                    if (!context.IsDryRun)
                    {
                        _ = context.Transaction("BIMproxy: delete selection", () => document.Delete(filter.Id));
                    }

                    return new ManageSelectionsResult(request.Operation, [info], 0);
                }

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'list', 'save', 'load' or 'delete'.");
        }
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageSelectionsRequest> context, WriteChangeSnapshot changes)
    {
        if (!context.IsDryRun && string.Equals(context.Request.Operation, SelectionOperations.Delete, StringComparison.Ordinal))
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.ContainsDeletions);
        }

        return base.BuildUndoHook(context, changes);
    }

    private static string RequireName(ManageSelectionsRequest request)
    {
        string name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' is required for this operation.", "Pass the name of the saved selection (see 'list').");
        }

        if (name.Length > MaxNameLength)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The name is too long.", "Use at most " + MaxNameLength.ToString(CultureInfo.InvariantCulture) + " characters.");
        }

        return name;
    }

    private static void RequireActive(WriteContext<ManageSelectionsRequest> context)
    {
        if (!context.Document.Reference.IsActive)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Selection can only be changed on the active UI document.",
                "Omit 'documentId' or activate the target document in Revit first.");
        }
    }

    private static List<ElementId> ValidateIds(Document document, ManageSelectionsRequest request)
    {
        IReadOnlyList<long>? ids = request.Ids;
        if (ids is null || ids.Count == 0 || ids.Count > ManageSelectionsTool.MaxIds)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' must hold 1 to " + ManageSelectionsTool.MaxIds.ToString(CultureInfo.InvariantCulture) + " element ids.",
                "Pass the ids to save.");
        }

        var result = new List<ElementId>(ids.Count);
        var seen = new HashSet<long>();
        foreach (long id in ids)
        {
            if (id <= 0 || document.GetElement(new ElementId(id)) is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id does not correspond to an element of this document.",
                    "Check the ids with query_elements.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            if (seen.Add(id))
            {
                result.Add(new ElementId(id));
            }
        }

        return result;
    }

    private static string EnsureNewName(Document document, string name)
    {
        // Selection filters and parameter filters share one name space.
        using var elementCollector1 = new FilteredElementCollector(document);
        bool used = elementCollector1
            .OfClass(typeof(FilterElement))
            .Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        if (used)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A filter or saved selection of that name already exists.",
                "Choose another name, or delete the saved selection first.");
        }

        return name;
    }

    private static List<SelectionFilterElement> AllSelections(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(SelectionFilterElement))
            .Cast<SelectionFilterElement>()
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static SelectionFilterElement FindSelection(Document document, string name)
    {
        List<SelectionFilterElement> matches = AllSelections(document)
            .Where(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new BimproxyException(ErrorCodes.InvalidArguments, "No saved selection has this name.", "Use 'list' to see the saved selections."),
            _ => throw new BimproxyException(ErrorCodes.AmbiguousName, "Several saved selections have this name (they differ by case).", "Ask the user to rename one of them."),
        };
    }

    private static List<ElementId> ExistingIds(SelectionFilterElement filter)
    {
        Document document = filter.Document;
        List<ElementId> ids = filter.GetElementIds().Where(id => document.GetElement(id) is not null).ToList();
        if (ids.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No element of this saved selection exists any more.",
                "Delete the saved selection, or save a new one.");
        }

        return ids;
    }

    private static int ViewsUsing(Document document, ElementId filterId)
    {
        int count = 0;
        using var elementCollector2 = new FilteredElementCollector(document);
        foreach (View view in elementCollector2.OfClass(typeof(View)).Cast<View>())
        {
            // View.GetFilters: since Revit 2012. Some view kinds do not support filters.
            try
            {
                if (view.GetFilters().Contains(filterId))
                {
                    count++;
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                continue;
            }
        }

        return count;
    }

    private SavedSelectionInfo Describe(SelectionFilterElement filter) => new(
        RevitElements.ToRef(filter),
        _text.Create(filter.Name, DataClass.Technical),
        filter.GetElementIds().Count(id => filter.Document.GetElement(id) is not null));
}
