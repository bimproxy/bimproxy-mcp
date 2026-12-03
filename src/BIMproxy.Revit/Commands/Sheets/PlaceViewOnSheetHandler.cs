// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Sheets;

/// <summary>Handler for <c>place_view_on_sheet</c> (sheets, Write): places a view as a viewport, or a schedule, on a sheet.</summary>
public sealed class PlaceViewOnSheetHandler : RevitWriteHandler<PlaceViewOnSheetRequest, PlaceViewOnSheetResult>
{
    private const string ViewportKind = "viewport";
    private const string ScheduleKind = "schedule";

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public PlaceViewOnSheetHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SheetWriteTools.PlaceViewOnSheet;

    /// <inheritdoc />
    protected override JsonTypeInfo<PlaceViewOnSheetRequest> RequestTypeInfo => ContractsJsonContext.Default.PlaceViewOnSheetRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<PlaceViewOnSheetResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultPlaceViewOnSheetResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<PlaceViewOnSheetRequest> context)
    {
        (ViewSheet sheet, View view) = Validate(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: 1,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Place view #{0} on sheet #{1}.", RevitElements.ToInt64(view.Id), RevitElements.ToInt64(sheet.Id)));
    }

    /// <inheritdoc />
    protected override PlaceViewOnSheetResult Apply(WriteContext<PlaceViewOnSheetRequest> context)
    {
        Document document = context.Document.Document;
        (ViewSheet sheet, View view) = Validate(document, context.Request);
        bool isSchedule = view is ViewSchedule;
        XYZ point = context.Request.Position is { } p
            ? new XYZ(SheetWriteHelpers.ToFeet(p.X), SheetWriteHelpers.ToFeet(p.Y), 0)
            : isSchedule ? SheetWriteHelpers.OutlineTopLeft(sheet) : SheetWriteHelpers.OutlineCentre(sheet);

        Element placement = context.Transaction("BIMproxy: place view on sheet", () =>
            isSchedule
                // ScheduleSheetInstance.Create: since Revit 2014.
                ? ScheduleSheetInstance.Create(document, sheet.Id, view.Id, point)
                // Viewport.Create: since Revit 2013.
                : (Element)Viewport.Create(document, sheet.Id, view.Id, point));

        context.RecordCreated(placement);
        return new PlaceViewOnSheetResult(
            RevitElements.ToRef(placement),
            isSchedule ? ScheduleKind : ViewportKind,
            SheetWriteHelpers.ToSheetInfo(sheet, _text),
            RevitElements.ToRef(view),
            new SheetPoint(SheetWriteHelpers.ToMetres(point.X), SheetWriteHelpers.ToMetres(point.Y)));
    }

    private static (ViewSheet Sheet, View View) Validate(Document document, PlaceViewOnSheetRequest request)
    {
        ViewSheet sheet = SheetWriteHelpers.ResolveSheet(document, request.SheetId);
        if (request.ViewId <= 0 || document.GetElement(new ElementId(request.ViewId)) is not View view)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'viewId' does not correspond to a view in this document.",
                "Call list_views to find valid view ids.");
        }

        if (view is ViewSheet || view.IsTemplate || ViewWriteHelpers.IsExcludedViewType(view.ViewType))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This view cannot be placed on a sheet (sheet, view template or internal view).",
                "Pass a plan, section, elevation, 3D, drafting, legend or schedule view id from list_views.");
        }

        if (request.Position is { } position
            && (double.IsNaN(position.X) || double.IsNaN(position.Y) || double.IsInfinity(position.X) || double.IsInfinity(position.Y)
                || Math.Abs(position.X) > 10 || Math.Abs(position.Y) > 10))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'position' must be on the sheet, in metres (within 10 m of the origin).",
                "Pass a position in metres, for example {\"x\": 0.4, \"y\": 0.3}, or omit it to centre the view.");
        }

        if (view is ViewSchedule schedule)
        {
            if (schedule.IsTitleblockRevisionSchedule || schedule.IsInternalKeynoteSchedule)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revision schedules of title blocks and keynote schedules cannot be placed on a sheet.",
                    "Choose another schedule from list_views.");
            }

            return (sheet, view);
        }

        // Viewport.CanAddViewToSheet: since Revit 2013. A legend can be on many sheets, but only once on each.
        if (!Viewport.CanAddViewToSheet(document, sheet.Id, view.Id))
        {
            if (view.ViewType == ViewType.Legend)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This legend is already on this sheet (a legend can be on many sheets, once on each).",
                    "Place it on another sheet, or duplicate the legend with duplicate_view for a second copy on this sheet.");
            }

            ViewSheet? other = FindSheetHolding(document, view.Id);
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                other is null
                    ? "Revit cannot place this view on this sheet."
                    : "This view is already placed on a sheet; a view can be on one sheet only.",
                other is null
                    ? "Check that the view is not empty and not already on the sheet."
                    : "Duplicate the view with duplicate_view and place the copy, or remove the existing viewport with delete_elements.",
                other is null ? null : ErrorDetails.Technical(("placedOnSheetId", RevitElements.ToInt64(other.Id).ToString(CultureInfo.InvariantCulture))));
        }

        return (sheet, view);
    }

    private static ViewSheet? FindSheetHolding(Document document, ElementId viewId)
    {
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(ViewSheet))
            .Cast<ViewSheet>()
            .FirstOrDefault(s => s.GetAllPlacedViews().Contains(viewId));
    }
}
