// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Schedules;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;

namespace BIMproxy.Revit.Commands.Schedules;

/// <summary>Fonts, colours and unit formats of schedule fields, title and headings, and the capture of their state for undo.</summary>
internal static class ScheduleStyleSupport
{
    public const string TitleTarget = "title";
    public const string HeadingsTarget = "headings";

    // Grouped headings add rows above the row of the field headings.
    private const int MaxHeadingRows = 4;

    public static bool HasStyle(ScheduleChange c) =>
        c.FontName is not null || c.FontSizePt is not null || c.Bold is not null || c.Italic is not null
        || c.Underline is not null || c.TextColor is not null || c.BackgroundColor is not null;

    public static bool HasUnitFormat(ScheduleChange c) =>
        c.Unit is not null || c.Symbol is not null || c.Accuracy is not null || c.SuppressTrailingZeros is not null || c.UseProjectUnits is not null;

    /// <summary>Checks the style and unit arguments of a change without touching the model.</summary>
    public static void Validate(ScheduleChange c)
    {
        if (c.TextColor is not null)
        {
            _ = HexColor.Parse(c.TextColor, "textColor");
        }

        if (c.BackgroundColor is not null)
        {
            _ = HexColor.Parse(c.BackgroundColor, "backgroundColor");
        }

        if (c.UseProjectUnits == true && (c.Unit is not null || c.Symbol is not null || c.Accuracy is not null || c.SuppressTrailingZeros is not null))
        {
            throw Invalid("'useProjectUnits' cannot be combined with other unit arguments.", "Pass either 'useProjectUnits' or the new format.");
        }

        if (c.FontSizePt is { } size && (double.IsNaN(size) || size < 1 || size > 200))
        {
            throw Invalid("'fontSizePt' must be between 1 and 200.", "Pass the text size in points.");
        }
    }

    /// <summary>Writes the style arguments into a cell style and marks them as overridden.</summary>
    public static void ApplyStyle(TableCellStyle style, ScheduleChange c)
    {
        TableCellStyleOverrideOptions options = style.GetCellStyleOverrideOptions();
        if (c.FontName is { } name)
        {
            style.FontName = name;
            options.Font = true;
        }

        if (c.FontSizePt is { } size)
        {
            style.TextSize = size;
            options.FontSize = true;
        }

        if (c.Bold is { } bold)
        {
            style.IsFontBold = bold;
            options.Bold = true;
        }

        if (c.Italic is { } italic)
        {
            style.IsFontItalic = italic;
            options.Italics = true;
        }

        if (c.Underline is { } underline)
        {
            style.IsFontUnderline = underline;
            options.Underline = true;
        }

        if (c.TextColor is { } text)
        {
            style.TextColor = ToColor(HexColor.Parse(text, "textColor"));
            options.FontColor = true;
        }

        if (c.BackgroundColor is { } background)
        {
            style.BackgroundColor = ToColor(HexColor.Parse(background, "backgroundColor"));
            options.BackgroundColor = true;
        }

        style.SetCellStyleOverrideOptions(options);
    }

    /// <summary>Applies the unit arguments to the number format of a field.</summary>
    public static void ApplyUnitFormat(ScheduleField field, ScheduleChange c)
    {
        ForgeTypeId spec = field.GetSpecTypeId();
        if (string.IsNullOrEmpty(spec.TypeId))
        {
            throw Invalid("This field is not a measurable quantity: it has no unit format.", "Pick a length, area, volume or angle field.");
        }

        FormatOptions options = field.GetFormatOptions();
        if (c.UseProjectUnits == true)
        {
            options.UseDefault = true;
            field.SetFormatOptions(options);
            return;
        }

        options.UseDefault = false;
        if (c.Unit is { } unitKey)
        {
            IList<ForgeTypeId> valid = UnitUtils.GetValidUnits(spec);
            ForgeTypeId unit = valid.FirstOrDefault(u => UnitKeys.Matches(unitKey, u.TypeId))
                ?? throw Invalid(
                    "The unit '" + unitKey + "' does not suit this field.",
                    "Use one of: " + string.Join(", ", valid.Select(u => UnitKeys.KeyOf(u.TypeId))) + ".");
            options.SetUnitTypeId(unit);
        }

        if (c.Symbol is { } symbolKey)
        {
            ForgeTypeId symbol = UnitKeys.Matches(symbolKey, null)
                ? new ForgeTypeId()
                : options.GetValidSymbols().FirstOrDefault(s => UnitKeys.Matches(symbolKey, s.TypeId))
                    ?? throw Invalid(
                        "The symbol '" + symbolKey + "' does not suit this unit.",
                        "Use 'none' or a symbol of the unit, for example 'mm' for millimeters.");
            options.SetSymbolTypeId(symbol);
        }

        if (c.Accuracy is { } accuracy)
        {
            if (!options.IsValidAccuracy(accuracy))
            {
                throw Invalid("This rounding is not valid for the unit.", "Use a power of ten such as 1, 0.1 or 0.01 in the display unit.");
            }

            options.Accuracy = accuracy;
        }

        if (c.SuppressTrailingZeros is { } trailing)
        {
            if (trailing && !options.CanSuppressTrailingZeros())
            {
                throw Invalid("'suppressTrailingZeros' is not available for this unit.", "Leave it out.");
            }

            options.SuppressTrailingZeros = trailing;
        }

        field.SetFormatOptions(options);
    }

    /// <summary>Applies a style to the title row or the headings row of a schedule, showing it first.</summary>
    public static void ApplySectionStyle(ViewSchedule schedule, string target, ScheduleChange c)
    {
        if (target == TitleTarget)
        {
            schedule.Definition.ShowTitle = true;
        }
        else
        {
            schedule.Definition.ShowHeaders = true;
        }

        schedule.Document.Regenerate();
        List<SectionCell> cells = [.. SectionCells(schedule, target)];
        if (cells.Count == 0)
        {
            throw Invalid("Revit shows no " + target + " cell that takes a style in this schedule.", "Style the columns with update_field instead.");
        }

        TableData table = schedule.GetTableData();
        foreach (SectionCell cell in cells)
        {
            TableSectionData section = table.GetSectionData(cell.Section);
            TableCellStyle style = section.GetTableCellStyle(cell.Row, cell.Column);
            ApplyStyle(style, c);
            section.SetCellStyle(cell.Row, cell.Column, style);
        }
    }

    /// <summary>Captures the styles of the title and headings cells.</summary>
    public static JsonObject CaptureSections(ViewSchedule schedule)
    {
        var result = new JsonObject();
        TableData table = schedule.GetTableData();
        foreach (string target in new[] { TitleTarget, HeadingsTarget })
        {
            var cells = new JsonArray();
            foreach (SectionCell cell in SectionCells(schedule, target))
            {
                JsonObject saved = CaptureStyle(table.GetSectionData(cell.Section).GetTableCellStyle(cell.Row, cell.Column));
                saved["row"] = cell.Row;
                saved["col"] = cell.Column;
                cells.Add(saved);
            }

            result[target] = cells;
        }

        return result;
    }

    /// <summary>
    /// Puts back the styles of the title and headings cells captured by <see cref="CaptureSections"/>; a cell shown now that was not
    /// captured (its row was hidden) loses its overrides. Call it before hiding the title or headings again.
    /// </summary>
    public static void RestoreSections(ViewSchedule schedule, JsonObject? saved)
    {
        if (saved is null)
        {
            return;
        }

        TableData table = schedule.GetTableData();
        foreach (string target in new[] { TitleTarget, HeadingsTarget })
        {
            Dictionary<(int, int), JsonObject> captured = (saved[target] as JsonArray ?? [])
                .OfType<JsonObject>()
                .ToDictionary(cell => ((int)cell["row"]!, (int)cell["col"]!));
            foreach (SectionCell cell in SectionCells(schedule, target))
            {
                TableSectionData section = table.GetSectionData(cell.Section);
                TableCellStyle style = section.GetTableCellStyle(cell.Row, cell.Column);
                if (captured.TryGetValue((cell.Row, cell.Column), out JsonObject? state))
                {
                    RestoreStyle(style, state);
                }
                else
                {
                    TableCellStyleOverrideOptions options = style.GetCellStyleOverrideOptions();
                    options.SetAllOverrides(false);
                    style.SetCellStyleOverrideOptions(options);
                }

                section.SetCellStyle(cell.Row, cell.Column, style);
            }
        }
    }

    /// <summary>Captures the font and colours of a cell style, and which of them are overridden.</summary>
    public static JsonObject CaptureStyle(TableCellStyle style)
    {
        TableCellStyleOverrideOptions options = style.GetCellStyleOverrideOptions();
        return new JsonObject
        {
            ["font"] = style.FontName,
            ["size"] = style.TextSize,
            ["bold"] = style.IsFontBold,
            ["italic"] = style.IsFontItalic,
            ["underline"] = style.IsFontUnderline,
            ["text"] = ColorValue(style.TextColor),
            ["background"] = ColorValue(style.BackgroundColor),
            ["oFont"] = options.Font,
            ["oSize"] = options.FontSize,
            ["oBold"] = options.Bold,
            ["oItalic"] = options.Italics,
            ["oUnderline"] = options.Underline,
            ["oText"] = options.FontColor,
            ["oBackground"] = options.BackgroundColor,
        };
    }

    /// <summary>Writes a captured state into a cell style, values and override flags.</summary>
    public static void RestoreStyle(TableCellStyle style, JsonObject saved)
    {
        TableCellStyleOverrideOptions options = style.GetCellStyleOverrideOptions();
        if ((string?)saved["font"] is { Length: > 0 } font)
        {
            style.FontName = font;
        }

        style.TextSize = (double)saved["size"]!;
        style.IsFontBold = (bool)saved["bold"]!;
        style.IsFontItalic = (bool)saved["italic"]!;
        style.IsFontUnderline = (bool)saved["underline"]!;
        if (saved["text"] is { } text)
        {
            style.TextColor = FromValue((int)text);
        }

        if (saved["background"] is { } background)
        {
            style.BackgroundColor = FromValue((int)background);
        }

        options.Font = (bool)saved["oFont"]!;
        options.FontSize = (bool)saved["oSize"]!;
        options.Bold = (bool)saved["oBold"]!;
        options.Italics = (bool)saved["oItalic"]!;
        options.Underline = (bool)saved["oUnderline"]!;
        options.FontColor = (bool)saved["oText"]!;
        options.BackgroundColor = (bool)saved["oBackground"]!;
        style.SetCellStyleOverrideOptions(options);
    }

    /// <summary>
    /// The cells of the title (first row of the header section) or of the headings. Revit keeps the column headings in the body section,
    /// above the rows of elements: the headings are the first body rows down to the one that reads the field headings (grouped headings
    /// sit above it).
    /// </summary>
    private static IEnumerable<SectionCell> SectionCells(ViewSchedule schedule, string target)
    {
        ScheduleDefinition definition = schedule.Definition;
        TableData table = schedule.GetTableData();
        if (target == TitleTarget)
        {
            TableSectionData header = table.GetSectionData(SectionType.Header);
            if (definition.ShowTitle && header.NumberOfRows > 0 && header.AllowOverrideCellStyle(header.FirstRowNumber, header.FirstColumnNumber))
            {
                yield return new SectionCell(SectionType.Header, header.FirstRowNumber, header.FirstColumnNumber);
            }

            yield break;
        }

        TableSectionData body = table.GetSectionData(SectionType.Body);
        if (!definition.ShowHeaders || body.NumberOfRows == 0)
        {
            yield break;
        }

        List<string> headings = Enumerable.Range(0, definition.GetFieldCount())
            .Select(definition.GetField)
            .Where(f => !f.IsHidden)
            .Select(f => f.ColumnHeading)
            .ToList();
        if (headings.Count != body.NumberOfColumns)
        {
            yield break;
        }

        int last = Math.Min(body.LastRowNumber, body.FirstRowNumber + MaxHeadingRows - 1);
        for (int row = body.FirstRowNumber; row <= last; row++)
        {
            int r = row;
            if (!headings.Select((heading, i) => schedule.GetCellText(SectionType.Body, r, body.FirstColumnNumber + i) == heading).All(match => match))
            {
                continue;
            }

            for (int top = body.FirstRowNumber; top <= row; top++)
            {
                for (int column = body.FirstColumnNumber; column <= body.LastColumnNumber; column++)
                {
                    if (body.AllowOverrideCellStyle(top, column))
                    {
                        yield return new SectionCell(SectionType.Body, top, column);
                    }
                }
            }

            yield break;
        }
    }

    private static int? ColorValue(Color? color) =>
        color is { IsValid: true } ? (color.Red << 16) | (color.Green << 8) | color.Blue : null;

    private static Color FromValue(int value) => new((byte)((value >> 16) & 0xFF), (byte)((value >> 8) & 0xFF), (byte)(value & 0xFF));

    private static Color ToColor(HexColor hex) => new(hex.Red, hex.Green, hex.Blue);

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);

    private readonly record struct SectionCell(SectionType Section, int Row, int Column);
}
