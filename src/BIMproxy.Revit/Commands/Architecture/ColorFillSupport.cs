// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Reads, builds and restores color fill schemes. Main thread only.</summary>
internal static class ColorFillSupport
{
    /// <summary>Marks the first entry of a scheme by range, which has no lower bound.</summary>
    public const string RangeStart = "min";

    private static readonly string[] Palette =
    [
        "#E6194B", "#3CB44B", "#FFE119", "#4363D8", "#F58231", "#911EB4",
        "#46F0F0", "#F032E6", "#BCF60C", "#FABEBE", "#008080", "#E6BEFF",
    ];

    /// <summary>Gets the schemes of the document, by name.</summary>
    public static List<ColorFillScheme> Schemes(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return [.. collector.OfClass(typeof(ColorFillScheme)).Cast<ColorFillScheme>().OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => RevitElements.ToInt64(s.Id))];
    }

    /// <summary>Returns the scheme with this id, or refuses.</summary>
    public static ColorFillScheme Require(Document document, long? id)
    {
        if (id is not > 0 || document.GetElement(new ElementId(id.Value)) is not ColorFillScheme scheme)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'schemeId' is not a color fill scheme.", "Call list_color_fill_schemes.");
        }

        return scheme;
    }

    /// <summary>Gets the built-in category name of a scheme (OST_Rooms...).</summary>
    public static string CategoryName(ColorFillScheme scheme) => ((BuiltInCategory)RevitElements.ToInt64(scheme.CategoryId)).ToString();

    /// <summary>Gets the unit key of the numeric values of a scheme, or null when it has none.</summary>
    public static ForgeTypeId? NumericUnit(ColorFillScheme scheme)
    {
        if (scheme.StorageType != StorageType.Double)
        {
            return null;
        }

        FormatOptions options = scheme.GetFormatOptions();
        if (options.UseDefault)
        {
            return null;
        }

        ForgeTypeId unit = options.GetUnitTypeId();
        return string.IsNullOrEmpty(unit.TypeId) ? null : unit;
    }

    /// <summary>Gets the display name of the parameter of a scheme.</summary>
    public static string ParameterName(Document document, ElementId id) => ParameterLabel(document, RevitElements.ToInt64(id));

    /// <summary>Resolves a parameter given by name or built-in id among those the scheme supports.</summary>
    public static ElementId ResolveParameter(Document document, ColorFillScheme scheme, string text)
    {
        List<ElementId> supported = [.. scheme.GetSupportedParameterIds()];
        string wanted = text.Trim();
        foreach (ElementId id in supported)
        {
            long value = RevitElements.ToInt64(id);
            if (string.Equals(ParameterLabel(document, value), wanted, StringComparison.OrdinalIgnoreCase)
                || (value < 0 && string.Equals(((BuiltInParameter)value).ToString(), wanted, StringComparison.OrdinalIgnoreCase)))
            {
                return id;
            }
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "The scheme cannot be based on this parameter.",
            "Use one of 'details.valid' (names or built-in ids).",
            ErrorDetails.Technical(("valid", string.Join(", ", supported.Select(id => ParameterLabel(document, RevitElements.ToInt64(id))).Distinct().OrderBy(n => n, StringComparer.Ordinal).Take(80)))));
    }

    /// <summary>Reads a scheme for the tool responses; a read Revit refuses leaves its field empty instead of failing the list.</summary>
    public static ColorFillSchemeInfo ToInfo(Document document, ColorFillScheme scheme, ModelTextFactory text)
    {
        ForgeTypeId? unit = Safe(() => NumericUnit(scheme), null);
        bool byRange = Safe(() => scheme.IsByRange, false);
        IList<ColorFillSchemeEntry> entries = Safe<IList<ColorFillSchemeEntry>>(() => scheme.GetEntries(), []);
        return new ColorFillSchemeInfo(
            RevitElements.ToRef(scheme),
            text.Create(Safe(() => scheme.Name, string.Empty), DataClass.Technical),
            text.Create(Safe(() => scheme.Title, string.Empty), DataClass.FreeText),
            Safe(() => CategoryName(scheme), string.Empty),
            text.Create(Safe(() => ParameterName(document, scheme.ParameterDefinition), string.Empty), DataClass.Technical),
            Safe(() => scheme.StorageType.ToString(), string.Empty),
            byRange,
            unit is null ? null : UnitKeys.KeyOf(unit.TypeId),
            Safe(() => scheme.AreaSchemeId is { } area && area != ElementId.InvalidElementId ? RevitElements.ToInt64(area) : (long?)null, null),
            [.. entries.Select((entry, index) => Safe(() => ToEntry(entry, index, byRange, unit, text), null)).OfType<ColorFillEntryInfo>()]);
    }

    /// <summary>Runs a read of the Revit API; when Revit refuses it (or an argument is out of range), returns the fallback.</summary>
    public static T Safe<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or Autodesk.Revit.Exceptions.InvalidOperationException or Autodesk.Revit.Exceptions.ArgumentException or ArgumentException)
        {
            return fallback;
        }
    }

    /// <summary>Parses the value of an entry given by the caller for the storage type of a scheme.</summary>
    public static void SetValue(ColorFillSchemeEntry entry, JsonElement value, bool first, bool byRange, ForgeTypeId? unit)
    {
        bool minimum = byRange && first && value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), RangeStart, StringComparison.OrdinalIgnoreCase);
        switch (entry.StorageType)
        {
            case StorageType.String:
                entry.SetStringValue(value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText());
                break;
            case StorageType.Integer:
                entry.SetIntegerValue(minimum ? int.MinValue : ReadNumber(value, "an integer", v => (int)v));
                break;
            case StorageType.Double:
                double number = minimum ? -double.MaxValue : ReadNumber(value, "a number", v => v);
                entry.SetDoubleValue(minimum || unit is null ? number : UnitUtils.ConvertToInternalUnits(number, unit));
                break;
            case StorageType.ElementId:
                entry.SetElementIdValue(new ElementId(ReadNumber(value, "an element id", v => (long)v)));
                break;
        }
    }

    /// <summary>Builds a new entry for a scheme, with a colour and the solid fill pattern unless given.</summary>
    public static ColorFillSchemeEntry NewEntry(Document document, ColorFillScheme scheme, ColorFillEntryInput input, int index, ColorFillSchemeEntry? existing)
    {
        var entry = new ColorFillSchemeEntry(scheme.StorageType);
        SetValue(entry, input.Value, index == 0, scheme.IsByRange, NumericUnit(scheme));
        HexColor color = input.Color is { } hex
            ? HexColor.Parse(hex, "entries[].color")
            : existing is { Color: { IsValid: true } kept }
                ? new HexColor(kept.Red, kept.Green, kept.Blue)
                : HexColor.Parse(Palette[index % Palette.Length], "palette");
        entry.Color = new Color(color.Red, color.Green, color.Blue);
        entry.FillPatternId = input.FillPatternId is { } pattern ? new ElementId(pattern) : existing?.FillPatternId ?? SolidPattern(document);
        string valueText = input.Value.ValueKind == JsonValueKind.String ? input.Value.GetString() ?? string.Empty : input.Value.GetRawText();
        string caption = input.Caption ?? (string.IsNullOrWhiteSpace(existing?.Caption) ? valueText : existing!.Caption);
        if (string.IsNullOrWhiteSpace(caption))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "An entry needs a caption: its value and its caption are both empty.", "Give a non-empty value or caption.");
        }

        entry.Caption = caption;
        entry.IsVisible = input.Visible ?? existing?.IsVisible ?? true;
        return entry;
    }

    /// <summary>Finds the entry of a list that holds the same value as another one.</summary>
    public static ColorFillSchemeEntry? Match(IEnumerable<ColorFillSchemeEntry> entries, ColorFillSchemeEntry entry) =>
        entries.FirstOrDefault(e => e.StorageType == entry.StorageType && SameValue(e, entry));

    /// <summary>Captures the state of a scheme, for undo.</summary>
    public static UndoOperation Capture(ColorFillScheme scheme)
    {
        var entries = new JsonArray();
        foreach (ColorFillSchemeEntry entry in scheme.GetEntries())
        {
            var item = new JsonObject
            {
                ["color"] = ColorValue(entry.Color),
                ["caption"] = entry.Caption,
                ["pattern"] = RevitElements.ToInt64(entry.FillPatternId),
                ["visible"] = entry.IsVisible,
            };
            switch (entry.StorageType)
            {
                case StorageType.String:
                    item["s"] = entry.GetStringValue();
                    break;
                case StorageType.Integer:
                    item["i"] = entry.GetIntegerValue();
                    break;
                case StorageType.Double:
                    item["d"] = entry.GetDoubleValue();
                    break;
                case StorageType.ElementId:
                    item["e"] = RevitElements.ToInt64(entry.GetElementIdValue());
                    break;
            }

            entries.Add(item);
        }

        var state = new JsonObject
        {
            ["title"] = scheme.Title,
            ["parameter"] = RevitElements.ToInt64(scheme.ParameterDefinition),
            ["byRange"] = scheme.IsByRange,
            ["entries"] = entries,
        };
        return new UndoOperation(
            RevitElements.ToInt64(scheme.Id),
            scheme.UniqueId,
            UndoOperationKind.RestoreDocumentSettings,
            ParameterKey: Commands.Documents.DocumentSettingsSupport.ColorFillKey,
            StringValue: state.ToJsonString());
    }

    /// <summary>Puts back a state captured by <see cref="Capture"/>.</summary>
    public static void Undo(Element element, UndoOperation op)
    {
        if (element is not ColorFillScheme scheme || op.StringValue is null || JsonNode.Parse(op.StringValue) is not JsonObject state)
        {
            return;
        }

        if ((string?)state["title"] is { } savedTitle && !string.IsNullOrWhiteSpace(savedTitle))
        {
            scheme.Title = savedTitle;
        }

        var parameter = new ElementId((long)state["parameter"]!);
        if (scheme.ParameterDefinition != parameter)
        {
            scheme.ParameterDefinition = parameter;
        }

        bool byRange = (bool)state["byRange"]!;
        if (scheme.IsByRange != byRange)
        {
            scheme.IsByRange = byRange;
        }

        var entries = new List<ColorFillSchemeEntry>();
        foreach (JsonNode? node in (JsonArray)state["entries"]!)
        {
            var saved = (JsonObject)node!;
            var entry = new ColorFillSchemeEntry(scheme.StorageType);
            if (saved["s"] is { } s)
            {
                entry.SetStringValue((string)s!);
            }
            else if (saved["i"] is { } i)
            {
                entry.SetIntegerValue((int)i);
            }
            else if (saved["d"] is { } d)
            {
                entry.SetDoubleValue((double)d);
            }
            else if (saved["e"] is { } e)
            {
                entry.SetElementIdValue(new ElementId((long)e));
            }

            int color = (int)saved["color"]!;
            entry.Color = new Color((byte)((color >> 16) & 0xFF), (byte)((color >> 8) & 0xFF), (byte)(color & 0xFF));
            if ((string?)saved["caption"] is { } savedCaption && !string.IsNullOrWhiteSpace(savedCaption))
            {
                entry.Caption = savedCaption;
            }

            entry.FillPatternId = new ElementId((long)saved["pattern"]!);
            entry.IsVisible = (bool)saved["visible"]!;
            entries.Add(entry);
        }

        scheme.SetEntries(entries);
    }

    private static ColorFillEntryInfo ToEntry(ColorFillSchemeEntry entry, int index, bool byRange, ForgeTypeId? unit, ModelTextFactory text)
    {
        string value = entry.StorageType switch
        {
            StorageType.String => entry.GetStringValue(),
            StorageType.Integer => byRange && index == 0 && entry.GetIntegerValue() == int.MinValue
                ? RangeStart
                : entry.GetIntegerValue().ToString(CultureInfo.InvariantCulture),
            StorageType.Double => byRange && index == 0 && entry.GetDoubleValue() <= -double.MaxValue / 2
                ? RangeStart
                : Math.Round(unit is null ? entry.GetDoubleValue() : UnitUtils.ConvertFromInternalUnits(entry.GetDoubleValue(), unit), 6).ToString(CultureInfo.InvariantCulture),
            StorageType.ElementId => RevitElements.ToInt64(entry.GetElementIdValue()).ToString(CultureInfo.InvariantCulture),
            _ => string.Empty,
        };
        Color color = entry.Color;
        return new ColorFillEntryInfo(
            text.Create(value, DataClass.FreeText),
            text.Create(entry.Caption ?? string.Empty, DataClass.FreeText),
            color is { IsValid: true } ? new HexColor(color.Red, color.Green, color.Blue).ToString() : "#000000",
            entry.FillPatternId is { } pattern && pattern != ElementId.InvalidElementId ? RevitElements.ToInt64(pattern) : null,
            entry.IsVisible,
            entry.IsInUse);
    }

    private static bool SameValue(ColorFillSchemeEntry a, ColorFillSchemeEntry b) => a.StorageType switch
    {
        StorageType.String => string.Equals(a.GetStringValue(), b.GetStringValue(), StringComparison.Ordinal),
        StorageType.Integer => a.GetIntegerValue() == b.GetIntegerValue(),
        StorageType.Double => Math.Abs(a.GetDoubleValue() - b.GetDoubleValue()) < 1e-9,
        StorageType.ElementId => a.GetElementIdValue() == b.GetElementIdValue(),
        _ => false,
    };

    private static ElementId SolidPattern(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        FillPatternElement? solid = collector.OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .FirstOrDefault(p => p.GetFillPattern() is { IsSolidFill: true, Target: FillPatternTarget.Drafting });
        return solid?.Id ?? ElementId.InvalidElementId;
    }

    private static T ReadNumber<T>(JsonElement value, string what, Func<double, T> convert)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "An entry 'value' must be " + what + " for this scheme.", "Look at 'storageType' and 'unit' in list_color_fill_schemes.");
        }

        return convert(number);
    }

    private static string ParameterLabel(Document document, long id)
    {
        if (id == -1)
        {
            return string.Empty;
        }

        if (id < 0 && Enum.IsDefined(typeof(BuiltInParameter), (BuiltInParameter)id))
        {
            return Safe(() => LabelUtils.GetLabelFor((BuiltInParameter)id), ((BuiltInParameter)id).ToString());
        }

        return document.GetElement(new ElementId(id))?.Name ?? id.ToString(CultureInfo.InvariantCulture);
    }

    private static int ColorValue(Color? color) =>
        color is { IsValid: true } ? (color.Red << 16) | (color.Green << 8) | color.Blue : 0;
}
