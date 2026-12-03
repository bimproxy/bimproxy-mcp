// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Sheets;

/// <summary>Handler for <c>analyze_sheet_layout</c> (sheets, Read): title block size, viewport boxes, overlaps and empty sheets.</summary>
public sealed class AnalyzeSheetLayoutHandler : RevitToolHandler<AnalyzeSheetLayoutRequest, Page<SheetLayout>>
{
    private const int MaxSheetIds = 100;

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public AnalyzeSheetLayoutHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SheetManagementTools.AnalyzeSheetLayout;

    /// <inheritdoc />
    protected override JsonTypeInfo<AnalyzeSheetLayoutRequest> RequestTypeInfo => ContractsJsonContext.Default.AnalyzeSheetLayoutRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<SheetLayout>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageSheetLayout;

    /// <inheritdoc />
    protected override Page<SheetLayout> Execute(ToolCall<AnalyzeSheetLayoutRequest> toolCall)
    {
        Document document = toolCall.Document.Document;
        AnalyzeSheetLayoutRequest request = toolCall.Request;
        PageWindow window = _paginator.GetWindow(request with { Limit = request.Limit ?? SheetManagementTools.DefaultLayoutPageSize });

        List<ViewSheet> sheets;
        if (request.SheetIds is { } ids)
        {
            if (ids.Count is 0 or > MaxSheetIds)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'sheetIds' must hold 1 to 100 ids.", "Omit 'sheetIds' to analyse every sheet, page by page.");
            }

            sheets = ids.Distinct().Select(id => ResolveAnySheet(document, id)).ToList();
        }
        else
        {
            sheets = ViewReader.ReadSheets(document)
                .OrderBy(s => s.SheetNumber, StringComparer.Ordinal)
                .ThenBy(s => RevitElements.ToInt64(s.Id))
                .ToList();
        }

        return Paginator.Paginate(sheets, window, sheet => Analyze(document, sheet));
    }

    private static ViewSheet ResolveAnySheet(Document document, long id) =>
        id > 0 && document.GetElement(new ElementId(id)) is ViewSheet sheet
            ? sheet
            : throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A 'sheetIds' entry is not a sheet of this document.",
                "Call list_sheets to find valid sheet ids.",
                ErrorDetails.Technical(("sheetId", id.ToString(CultureInfo.InvariantCulture))));

    private SheetLayout Analyze(Document document, ViewSheet sheet)
    {
        FamilyInstance? titleBlock = SheetWriteHelpers.FindTitleBlock(document, sheet);
        SheetRect frame = FrameOf(sheet, titleBlock);

        List<Viewport> viewports = sheet.GetAllViewports()
            .Select(id => document.GetElement(id))
            .OfType<Viewport>()
            .OrderBy(v => RevitElements.ToInt64(v.Id))
            .ToList();
        List<SheetRect> rectangles = viewports.Select(ManageSheetsHandler.RectOf).ToList();

        var layouts = new List<ViewportLayout>(viewports.Count);
        for (int i = 0; i < viewports.Count; i++)
        {
            Element? view = document.GetElement(viewports[i].ViewId);
            layouts.Add(new ViewportLayout(
                RevitElements.ToRef(viewports[i]),
                view is null ? RevitElements.ToRef(viewports[i]) : RevitElements.ToRef(view),
                new SheetPoint(rectangles[i].MinX, rectangles[i].MinY),
                new SheetPoint(rectangles[i].MaxX, rectangles[i].MaxY)));
        }

        // ScheduleSheetInstance.IsTitleblockRevisionSchedule: since Revit 2013.
        using var collector = new FilteredElementCollector(document, sheet.Id);
        int schedules = collector.OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>().Count(s => !s.IsTitleblockRevisionSchedule);

        var issues = new List<LayoutIssue>();
        if (viewports.Count == 0 && schedules == 0 && !sheet.IsPlaceholder)
        {
            issues.Add(new LayoutIssue("empty", []));
        }

        foreach ((int first, int second) in SheetLayoutGeometry.FindOverlaps(rectangles))
        {
            issues.Add(new LayoutIssue("overlap", [RevitElements.ToInt64(viewports[first].Id), RevitElements.ToInt64(viewports[second].Id)]));
        }

        foreach (int index in SheetLayoutGeometry.FindOutside(frame, rectangles))
        {
            issues.Add(new LayoutIssue("outside_title_block", [RevitElements.ToInt64(viewports[index].Id)]));
        }

        return new SheetLayout(
            SheetWriteHelpers.ToSheetInfo(sheet, _text),
            titleBlock is null ? null : RevitElements.ToRef(titleBlock),
            new SheetPoint(frame.MinX, frame.MinY),
            new SheetPoint(frame.MaxX, frame.MaxY),
            layouts,
            schedules,
            issues);
    }

    private static SheetRect FrameOf(ViewSheet sheet, FamilyInstance? titleBlock)
    {
        // Element.get_BoundingBox(sheet): in a sheet view the box is in sheet coordinates.
        BoundingBoxXYZ? box = titleBlock?.get_BoundingBox(sheet);
        if (box is not null)
        {
            return new SheetRect(
                SheetWriteHelpers.ToMetres(box.Min.X),
                SheetWriteHelpers.ToMetres(box.Min.Y),
                SheetWriteHelpers.ToMetres(box.Max.X),
                SheetWriteHelpers.ToMetres(box.Max.Y));
        }

        BoundingBoxUV? outline = sheet.Outline;
        return outline is null
            ? new SheetRect(0, 0, 0, 0)
            : new SheetRect(
                SheetWriteHelpers.ToMetres(outline.Min.U),
                SheetWriteHelpers.ToMetres(outline.Min.V),
                SheetWriteHelpers.ToMetres(outline.Max.U),
                SheetWriteHelpers.ToMetres(outline.Max.V));
    }
}

/// <summary>Handler for <c>manage_view_sets</c> (sheets, Write): creates, updates and deletes named sets of views and sheets.</summary>
public sealed class ManageViewSetsHandler : RevitWriteHandler<ManageViewSetsRequest, ManageViewSetsResult>
{
    private const int MaxViews = 500;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ManageViewSetsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SheetManagementTools.ManageViewSets;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageViewSetsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageViewSetsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageViewSetsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageViewSetsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageViewSetsRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return prepared.Operation switch
        {
            ViewSetOperations.Create => new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create a view set."),
            ViewSetOperations.Update => new WritePlan(0, 1, 0, DeletedElementKinds.None, "Update a view set."),
            _ => new WritePlan(0, 0, 1, DeletedElementKinds.None, "Delete a view set."),
        };
    }

    /// <inheritdoc />
    protected override ManageViewSetsResult Apply(WriteContext<ManageViewSetsRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        string finalName = prepared.NewName ?? prepared.Name;

        context.Transaction("BIMproxy: " + prepared.Operation + " view set", () =>
        {
            PrintManager printManager = document.PrintManager;
            PrintRange previous = printManager.PrintRange;
            try
            {
                printManager.PrintRange = PrintRange.Select;
                ViewSheetSetting setting = printManager.ViewSheetSetting;
                Run(setting, prepared, context.Warn);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused this change to the view set.",
                    "Check that the name is not already used and that the views can be printed.",
                    ex);
            }
            finally
            {
                printManager.PrintRange = previous;
            }
        });

        if (prepared.Operation == ViewSetOperations.Delete)
        {
            return new ManageViewSetsResult(prepared.Operation, _text.Create(prepared.Name, DataClass.Technical), 0, null);
        }

        ViewSheetSet saved = FindSet(document, finalName)
            ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not save the view set.", "Check the print setup in Revit and retry.");
        if (prepared.Operation == ViewSetOperations.Create)
        {
            context.RecordCreated(saved);
        }
        else
        {
            context.RecordModified(saved);
        }

        return new ManageViewSetsResult(prepared.Operation, _text.Create(saved.Name, DataClass.Technical), saved.Views.Size, RevitElements.ToRef(saved));
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageViewSetsRequest> context, WriteChangeSnapshot changes) =>
        context.Request.Operation != ViewSetOperations.Create && !context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.NotYetSupported)
            : base.BuildUndoHook(context, changes);

    private static void Run(ViewSheetSetting setting, Prepared prepared, Action<string, string> warn)
    {
        // ViewSheetSetting, ViewSheetSet and ViewSet: since Revit 2008 (the print setup API).
        switch (prepared.Operation)
        {
            case ViewSetOperations.Create:
                {
                    IViewSheetSet previousSet = setting.CurrentViewSheetSet;
                    InSessionViewSheetSet inSession = setting.InSession;
                    setting.CurrentViewSheetSet = inSession;
                    inSession.Views = ToViewSet(prepared.Views, warn);
                    if (!setting.SaveAs(prepared.Name))
                    {
                        throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not save the view set.", "Check the print setup in Revit and retry.");
                    }

                    // Put the user's current print selection back (the new set was only needed to save it).
                    setting.CurrentViewSheetSet = previousSet;

                    break;
                }

            case ViewSetOperations.Update:
                {
                    setting.CurrentViewSheetSet = prepared.Existing!;
                    setting.CurrentViewSheetSet.Views = ToViewSet(prepared.Views, warn);
                    if (!setting.Save())
                    {
                        throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not save the view set.", "Check the print setup in Revit and retry.");
                    }

                    if (prepared.NewName is not null
                        && !string.Equals(prepared.NewName, prepared.Name, StringComparison.Ordinal)
                        && !setting.Rename(prepared.NewName))
                    {
                        throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not rename the view set.", "Choose another 'newName' and retry.");
                    }

                    break;
                }

            default:
                setting.CurrentViewSheetSet = prepared.Existing!;
                if (!setting.Delete())
                {
                    throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not delete the view set.", "Delete it in the print dialog of Revit.");
                }

                break;
        }
    }

    private static ViewSet ToViewSet(IReadOnlyList<View> views, Action<string, string> warn)
    {
        var set = new ViewSet();
        foreach (View view in views)
        {
            if (!set.Insert(view))
            {
                warn("view_not_added", "A view could not be added to the view set (it may already be in it or cannot be printed).");
            }
        }

        return set;
    }

    private static ViewSheetSet? FindSet(Document document, string name)
    {
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(ViewSheetSet))
            .Cast<ViewSheetSet>()
            .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
    }

    private static Prepared Prepare(Document document, ManageViewSetsRequest request)
    {
        string name = ViewWriteHelpers.ValidateViewName(request.Name);
        string? newName = request.NewName is null ? null : ViewWriteHelpers.ValidateViewName(request.NewName);
        ViewSheetSet? existing = FindSet(document, name);
        var views = new List<View>();

        switch (request.Operation)
        {
            case ViewSetOperations.Create:
                if (existing is not null)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "A view set already has this name.", "Choose another name, or use 'update'.");
                }

                views = ResolveViews(document, request.ViewIds);
                break;

            case ViewSetOperations.Update:
                RequireExisting(existing);
                views = ResolveViews(document, request.ViewIds);
                if (newName is not null && !string.Equals(newName, name, StringComparison.Ordinal) && FindSet(document, newName) is not null)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "A view set already has the new name.", "Choose another 'newName'.");
                }

                break;

            case ViewSetOperations.Delete:
                RequireExisting(existing);
                break;

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is not supported.", "Use create, update or delete.");
        }

        return new Prepared(request.Operation, name, newName, existing, views);
    }

    private static void RequireExisting(ViewSheetSet? existing)
    {
        if (existing is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "No view set has this name.", "Check the name; sets are created with 'create'.");
        }
    }

    private static List<View> ResolveViews(Document document, IReadOnlyList<long>? ids)
    {
        if (ids is null || ids.Count is 0 or > MaxViews)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewIds' must hold 1 to 500 ids.", "Pass views and sheets from list_views and list_sheets.");
        }

        var views = new List<View>(ids.Count);
        foreach (long id in ids.Distinct())
        {
            if (id <= 0 || document.GetElement(new ElementId(id)) is not View view || view.IsTemplate)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A 'viewIds' entry is not a view or a sheet of this document.",
                    "Pass ids from list_views and list_sheets (not view templates).",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            views.Add(view);
        }

        return views;
    }

    private sealed record Prepared(string Operation, string Name, string? NewName, ViewSheetSet? Existing, List<View> Views);
}
