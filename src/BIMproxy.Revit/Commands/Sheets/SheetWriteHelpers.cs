// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;

namespace BIMproxy.Revit.Commands.Sheets;

/// <summary>Shared helpers of the sheet write handlers. Main thread only.</summary>
internal static class SheetWriteHelpers
{
    /// <summary>Resolves a non-placeholder sheet by 64-bit element id.</summary>
    public static ViewSheet ResolveSheet(Document document, long sheetId)
    {
        if (sheetId <= 0 || document.GetElement(new ElementId(sheetId)) is not ViewSheet sheet)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'sheetId' does not correspond to a sheet in this document.",
                "Call list_sheets to find valid sheet ids.");
        }

        if (sheet.IsPlaceholder)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Views cannot be placed on a placeholder sheet.",
                "Choose a real sheet (isPlaceholder false in list_sheets) or create one with create_sheet.");
        }

        return sheet;
    }

    /// <summary>Throws when another sheet already uses <paramref name="number"/> (case-insensitive).</summary>
    public static void EnsureUniqueSheetNumber(Document document, string number)
    {
        using var collector = new FilteredElementCollector(document);
        bool exists = collector
            .OfClass(typeof(ViewSheet))
            .Cast<ViewSheet>()
            .Any(s => string.Equals(s.SheetNumber, number, StringComparison.OrdinalIgnoreCase));
        if (exists)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Another sheet already uses that sheet number.",
                "Choose an unused sheet number (call list_sheets) or omit 'number' to let Revit choose one.");
        }
    }

    /// <summary>Returns the title block instance placed on a sheet, or null.</summary>
    public static FamilyInstance? FindTitleBlock(Document document, ViewSheet sheet)
    {
        using var collector = new FilteredElementCollector(document, sheet.Id);
        return collector
            .OfCategory(BuiltInCategory.OST_TitleBlocks)
            .WhereElementIsNotElementType()
            .OfType<FamilyInstance>()
            .FirstOrDefault();
    }

    /// <summary>Builds the <see cref="SheetInfo"/> of a sheet, as list_sheets does.</summary>
    public static SheetInfo ToSheetInfo(ViewSheet sheet, ModelTextFactory text) => new(
        RevitElements.ToRef(sheet),
        text.Create(sheet.SheetNumber, DataClass.Technical),
        text.Create(sheet.Name, DataClass.Technical),
        sheet.IsPlaceholder,
        PlacedCount(sheet));

    /// <summary>
    /// Counts the views and schedules placed on a sheet. ViewSheet.GetAllPlacedViews leaves schedules out, so a schedule
    /// sheet would look empty; the revision schedule of the title block is not counted.
    /// </summary>
    public static int PlacedCount(ViewSheet sheet)
    {
        // ScheduleSheetInstance.IsTitleblockRevisionSchedule: since Revit 2013.
        using var collector = new FilteredElementCollector(sheet.Document, sheet.Id);
        int schedules = collector.OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>().Count(s => !s.IsTitleblockRevisionSchedule);
        return sheet.GetAllPlacedViews().Count + schedules;
    }

    /// <summary>Returns the size of a sheet outline in metres (zero when unknown).</summary>
    public static SheetPoint OutlineSize(ViewSheet sheet)
    {
        BoundingBoxUV outline = sheet.Outline;
        return outline is null
            ? new SheetPoint(0, 0)
            : new SheetPoint(ToMetres(outline.Max.U - outline.Min.U), ToMetres(outline.Max.V - outline.Min.V));
    }

    /// <summary>Returns the centre of a sheet outline in internal units.</summary>
    public static XYZ OutlineCentre(ViewSheet sheet)
    {
        BoundingBoxUV outline = sheet.Outline;
        return outline is null
            ? XYZ.Zero
            : new XYZ((outline.Min.U + outline.Max.U) / 2, (outline.Min.V + outline.Max.V) / 2, 0);
    }

    /// <summary>Returns the default top-left corner of a schedule on a sheet: 3 cm inside the top-left corner of the outline.</summary>
    /// <param name="sheet">The sheet.</param>
    public static XYZ OutlineTopLeft(ViewSheet sheet)
    {
        BoundingBoxUV outline = sheet.Outline;
        double margin = ToFeet(0.03);
        return outline is null
            ? XYZ.Zero
            : new XYZ(outline.Min.U + margin, outline.Max.V - margin, 0);
    }

    /// <summary>Converts internal feet to metres, rounded to 0.1 mm.</summary>
    public static double ToMetres(double feet) =>
        RevitUnits.ToRoundedMetres(feet);

    /// <summary>Converts metres to internal feet.</summary>
    public static double ToFeet(double metres) => RevitUnits.ToFeet(metres);
}
