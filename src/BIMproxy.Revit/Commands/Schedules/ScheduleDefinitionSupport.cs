// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;

namespace BIMproxy.Revit.Commands.Schedules;

/// <summary>Shared helpers of <c>get_schedule_definition</c>, <c>edit_schedule</c> and <c>find_schedule_elements</c>: names, units, capture and restore.</summary>
internal static class ScheduleDefinitionSupport
{
    /// <summary>Key under which the captured definition is stored in the undo operation.</summary>
    public const string DefinitionKey = "definition";

    private static readonly (ScheduleFilterType Type, string Name)[] FilterNames =
    [
        (ScheduleFilterType.Equal, "equal"),
        (ScheduleFilterType.NotEqual, "not_equal"),
        (ScheduleFilterType.GreaterThan, "greater"),
        (ScheduleFilterType.GreaterThanOrEqual, "greater_or_equal"),
        (ScheduleFilterType.LessThan, "less"),
        (ScheduleFilterType.LessThanOrEqual, "less_or_equal"),
        (ScheduleFilterType.Contains, "contains"),
        (ScheduleFilterType.NotContains, "not_contains"),
        (ScheduleFilterType.BeginsWith, "begins_with"),
        (ScheduleFilterType.EndsWith, "ends_with"),
        (ScheduleFilterType.HasValue, "has_value"),
        (ScheduleFilterType.HasNoValue, "has_no_value"),
    ];

    /// <summary>Gets the schedule of a request or throws a structured error.</summary>
    /// <param name="document">Document.</param>
    /// <param name="scheduleId">64-bit id.</param>
    /// <returns>The schedule.</returns>
    public static ViewSchedule GetSchedule(Document document, long scheduleId)
    {
        if (scheduleId <= 0
            || document.GetElement(new ElementId(scheduleId)) is not ViewSchedule schedule
            || schedule.IsTemplate)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'scheduleId' does not correspond to a schedule in this document.",
                "Call list_views and use a view of viewType 'Schedule'.");
        }

        return schedule;
    }

    /// <summary>Returns the key identifying a field inside one schedule: its type and its parameter id.</summary>
    /// <param name="field">The field.</param>
    /// <returns>The key.</returns>
    public static string Key(ScheduleField field) => Key(field.FieldType, field.ParameterId);

    /// <summary>Returns the key of a schedulable field.</summary>
    /// <param name="field">The field.</param>
    /// <returns>The key.</returns>
    public static string Key(SchedulableField field) => Key(field.FieldType, field.ParameterId);

    /// <summary>Returns the key of a field type and parameter id.</summary>
    /// <param name="type">Field type.</param>
    /// <param name="parameterId">Parameter id.</param>
    /// <returns>The key.</returns>
    public static string Key(ScheduleFieldType type, ElementId? parameterId) =>
        ((int)type).ToString(CultureInfo.InvariantCulture) + ":" + ParameterIdValue(parameterId).ToString(CultureInfo.InvariantCulture);

    /// <summary>Returns the 64-bit parameter id, or -1 when the field has none.</summary>
    /// <param name="parameterId">Parameter id.</param>
    /// <returns>The id value.</returns>
    public static long ParameterIdValue(ElementId? parameterId) => parameterId is null ? -1 : RevitElements.ToInt64(parameterId);

    /// <summary>Returns the built-in parameter name of a parameter id, or null.</summary>
    /// <param name="parameterId">Parameter id.</param>
    /// <returns>The name or null.</returns>
    public static string? BuiltInName(ElementId? parameterId)
    {
        long id = ParameterIdValue(parameterId);
        return id < -1 && Enum.IsDefined(typeof(BuiltInParameter), (BuiltInParameter)id) ? ((BuiltInParameter)id).ToString() : null;
    }

    /// <summary>Returns the type of a field in camel case.</summary>
    /// <param name="type">Field type.</param>
    /// <returns>The name.</returns>
    public static string TypeName(ScheduleFieldType type)
    {
        string name = type.ToString();
        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }

    /// <summary>Returns whether a field of this kind can be added again by an undo (it is plain data, not a calculation).</summary>
    /// <param name="type">Field type.</param>
    /// <returns>True when restorable.</returns>
    public static bool IsRestorable(ScheduleFieldType type) =>
        type is not (ScheduleFieldType.Formula or ScheduleFieldType.Percentage or ScheduleFieldType.CombinedParameter or ScheduleFieldType.CustomField);

    /// <summary>Returns the tool name of a filter type.</summary>
    /// <param name="type">Filter type.</param>
    /// <returns>The name.</returns>
    public static string FilterName(ScheduleFilterType type)
    {
        foreach ((ScheduleFilterType candidate, string name) in FilterNames)
        {
            if (candidate == type)
            {
                return name;
            }
        }

        string raw = type.ToString();
        return char.ToLowerInvariant(raw[0]) + raw.Substring(1);
    }

    /// <summary>Parses the name of a filter type (the tool names, and the names of <c>create_schedule</c>).</summary>
    /// <param name="name">The name.</param>
    /// <returns>The filter type, or null when unknown.</returns>
    public static ScheduleFilterType? ParseFilterType(string? name)
    {
        string text = (name ?? string.Empty).Trim();
        foreach ((ScheduleFilterType type, string known) in FilterNames)
        {
            if (string.Equals(known, text, StringComparison.OrdinalIgnoreCase))
            {
                return type;
            }
        }

        return new string(text.ToLowerInvariant().Where(c => c != '_').ToArray()) switch
        {
            "equals" => ScheduleFilterType.Equal,
            "notequals" => ScheduleFilterType.NotEqual,
            "greaterthan" => ScheduleFilterType.GreaterThan,
            "lessthan" => ScheduleFilterType.LessThan,
            "beginswith" => ScheduleFilterType.BeginsWith,
            "endswith" => ScheduleFilterType.EndsWith,
            _ => null,
        };
    }

    /// <summary>Returns the name of a display type.</summary>
    /// <param name="type">Display type.</param>
    /// <returns>The name.</returns>
    public static string DisplayName(ScheduleFieldDisplayType type) => type switch
    {
        ScheduleFieldDisplayType.Totals => "totals",
        ScheduleFieldDisplayType.Min => "min",
        ScheduleFieldDisplayType.Max => "max",
        ScheduleFieldDisplayType.MinMax => "min_max",
        _ => "standard",
    };

    /// <summary>Parses the name of a display type.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The display type, or null when unknown.</returns>
    public static ScheduleFieldDisplayType? ParseDisplay(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "standard" => ScheduleFieldDisplayType.Standard,
        "totals" => ScheduleFieldDisplayType.Totals,
        "min" => ScheduleFieldDisplayType.Min,
        "max" => ScheduleFieldDisplayType.Max,
        "min_max" => ScheduleFieldDisplayType.MinMax,
        _ => null,
    };

    /// <summary>Returns the name of an alignment.</summary>
    /// <param name="alignment">Alignment.</param>
    /// <returns>The name.</returns>
    public static string AlignmentName(ScheduleHorizontalAlignment alignment) => alignment switch
    {
        ScheduleHorizontalAlignment.Center => "center",
        ScheduleHorizontalAlignment.Right => "right",
        _ => "left",
    };

    /// <summary>Parses the name of an alignment.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The alignment, or null when unknown.</returns>
    public static ScheduleHorizontalAlignment? ParseAlignment(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "left" => ScheduleHorizontalAlignment.Left,
        "center" => ScheduleHorizontalAlignment.Center,
        "right" => ScheduleHorizontalAlignment.Right,
        _ => null,
    };

    /// <summary>Converts a number typed by the AI (metres, square metres, cubic metres, degrees) into Revit internal units.</summary>
    /// <param name="spec">Spec of the field.</param>
    /// <param name="value">The value.</param>
    /// <returns>The internal value.</returns>
    public static double ToInternal(ForgeTypeId spec, double value)
    {
        if (spec == SpecTypeId.Length)
        {
            return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Meters);
        }

        if (spec == SpecTypeId.Area)
        {
            return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.SquareMeters);
        }

        if (spec == SpecTypeId.Volume)
        {
            return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.CubicMeters);
        }

        return spec == SpecTypeId.Angle ? UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Degrees) : value;
    }

    /// <summary>Converts a Revit internal value into metres, square metres, cubic metres or degrees.</summary>
    /// <param name="spec">Spec of the field.</param>
    /// <param name="value">The internal value.</param>
    /// <returns>The converted value.</returns>
    public static double FromInternal(ForgeTypeId spec, double value)
    {
        if (spec == SpecTypeId.Length)
        {
            return UnitUtils.ConvertFromInternalUnits(value, UnitTypeId.Meters);
        }

        if (spec == SpecTypeId.Area)
        {
            return UnitUtils.ConvertFromInternalUnits(value, UnitTypeId.SquareMeters);
        }

        if (spec == SpecTypeId.Volume)
        {
            return UnitUtils.ConvertFromInternalUnits(value, UnitTypeId.CubicMeters);
        }

        return spec == SpecTypeId.Angle ? UnitUtils.ConvertFromInternalUnits(value, UnitTypeId.Degrees) : value;
    }

    /// <summary>Returns whether a text contains another, ignoring case.</summary>
    /// <param name="text">The text.</param>
    /// <param name="needle">The text to look for.</param>
    /// <returns>True when found.</returns>
    public static bool ContainsText(string text, string needle) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, needle, CompareOptions.OrdinalIgnoreCase) >= 0;

    /// <summary>Returns the column width of a field in millimetres.</summary>
    /// <param name="field">The field.</param>
    /// <returns>The width.</returns>
    public static double WidthMm(ScheduleField field) => Math.Round(field.SheetColumnWidth * 304.8, 2);

    /// <summary>Returns the value of a filter as text, in metres, square metres, cubic metres or degrees; null when it has none.</summary>
    /// <param name="definition">Definition owning the filter.</param>
    /// <param name="filter">The filter.</param>
    /// <returns>The text, or null.</returns>
    public static string? FilterValueText(ScheduleDefinition definition, ScheduleFilter filter)
    {
        if (filter.IsStringValue)
        {
            return filter.GetStringValue();
        }

        if (filter.IsDoubleValue)
        {
            ForgeTypeId spec = definition.GetField(filter.FieldId).GetSpecTypeId();
            return Math.Round(FromInternal(spec, filter.GetDoubleValue()), 6).ToString("0.######", CultureInfo.InvariantCulture);
        }

        if (filter.IsIntegerValue)
        {
            return filter.GetIntegerValue().ToString(CultureInfo.InvariantCulture);
        }

        return filter.IsElementIdValue ? RevitElements.ToInt64(filter.GetElementIdValue()).ToString(CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Finds an existing field by index, heading, name or built-in parameter.</summary>
    /// <param name="definition">Schedule definition.</param>
    /// <param name="parameters">Built-in parameter resolver.</param>
    /// <param name="text">Heading, name or built-in id.</param>
    /// <param name="index">Index, used instead of the text when given.</param>
    /// <returns>The field and its index.</returns>
    public static (ScheduleField Field, int Index) FindField(ScheduleDefinition definition, ParameterCatalog parameters, string? text, int? index)
    {
        int count = definition.GetFieldCount();
        if (index is { } position)
        {
            if (position < 0 || position >= count)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "'fieldIndex' {0} is outside the {1} fields of the schedule.", position, count),
                    "Call get_schedule_definition and use an index of 'fields'.");
            }

            return (definition.GetField(position), position);
        }

        string wanted = (text ?? string.Empty).Trim();
        if (wanted.Length == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A field is needed.", "Pass 'field' (heading, name or built-in id) or 'fieldIndex'.");
        }

        var matches = new List<int>();
        for (int i = 0; i < count; i++)
        {
            ScheduleField field = definition.GetField(i);
            if (string.Equals(field.ColumnHeading, wanted, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(i);
            }
        }

        if (matches.Count == 0)
        {
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(definition.GetField(i).GetName(), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(i);
                }
            }
        }

        if (matches.Count == 0 && parameters.Resolve(wanted) is ResolvedName<BuiltInParameter> resolved)
        {
            long builtIn = (long)resolved.Entry.Key;
            for (int i = 0; i < count; i++)
            {
                if (ParameterIdValue(definition.GetField(i).ParameterId) == builtIn)
                {
                    matches.Add(i);
                }
            }
        }

        if (matches.Count == 1)
        {
            return (definition.GetField(matches[0]), matches[0]);
        }

        string known = string.Join(", ", Enumerable.Range(0, count).Select(i => definition.GetField(i).ColumnHeading).Take(60));
        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            matches.Count == 0 ? "This schedule has no field with that name." : "Several fields have that name.",
            matches.Count == 0
                ? "Use a heading listed in 'details.fields', or 'fieldIndex' from get_schedule_definition."
                : "Use 'fieldIndex' from get_schedule_definition.",
            ErrorDetails.Technical(("field", wanted), ("fields", known)));
    }

    /// <summary>Captures the definition of a schedule as JSON, to restore it after a change.</summary>
    /// <param name="schedule">The schedule.</param>
    /// <returns>The captured state.</returns>
    public static JsonObject Capture(ViewSchedule schedule)
    {
        ScheduleDefinition definition = schedule.Definition;
        var fields = new JsonArray();
        for (int i = 0; i < definition.GetFieldCount(); i++)
        {
            ScheduleField field = definition.GetField(i);
            fields.Add(new JsonObject
            {
                ["type"] = (int)field.FieldType,
                ["param"] = ParameterIdValue(field.ParameterId),
                ["heading"] = field.ColumnHeading,
                ["hidden"] = field.IsHidden,
                ["width"] = field.SheetColumnWidth,
                ["align"] = (int)field.HorizontalAlignment,
                ["display"] = (int)field.DisplayType,
                ["name"] = field.GetName(),
                ["format"] = CaptureFormat(field),
            });
        }

        var filters = new JsonArray();
        for (int i = 0; i < definition.GetFilterCount(); i++)
        {
            ScheduleFilter filter = definition.GetFilter(i);
            var item = new JsonObject
            {
                ["field"] = definition.GetFieldIndex(filter.FieldId),
                ["op"] = (int)filter.FilterType,
            };
            if (filter.IsStringValue)
            {
                item["kind"] = "s";
                item["s"] = filter.GetStringValue();
            }
            else if (filter.IsDoubleValue)
            {
                item["kind"] = "d";
                item["d"] = filter.GetDoubleValue();
            }
            else if (filter.IsIntegerValue)
            {
                item["kind"] = "i";
                item["i"] = filter.GetIntegerValue();
            }
            else if (filter.IsElementIdValue)
            {
                item["kind"] = "e";
                item["e"] = RevitElements.ToInt64(filter.GetElementIdValue());
            }
            else
            {
                item["kind"] = "n";
            }

            filters.Add(item);
        }

        var sorts = new JsonArray();
        for (int i = 0; i < definition.GetSortGroupFieldCount(); i++)
        {
            ScheduleSortGroupField sort = definition.GetSortGroupField(i);
            sorts.Add(new JsonObject
            {
                ["field"] = definition.GetFieldIndex(sort.FieldId),
                ["order"] = (int)sort.SortOrder,
                ["header"] = sort.ShowHeader,
                ["footer"] = sort.ShowFooter,
                ["footerCount"] = sort.ShowFooterCount,
                ["footerTitle"] = sort.ShowFooterTitle,
                ["blank"] = sort.ShowBlankLine,
            });
        }

        return new JsonObject
        {
            ["itemized"] = definition.IsItemized,
            ["grandTotal"] = definition.ShowGrandTotal,
            ["grandTotalCount"] = definition.ShowGrandTotalCount,
            ["grandTotalTitle"] = definition.ShowGrandTotalTitle,
            ["grandTitle"] = definition.GrandTotalTitle,
            ["fields"] = fields,
            ["filters"] = filters,
            ["sorts"] = sorts,
        };
    }

    /// <summary>Returns whether the number format of a field can be captured and restored exactly (it is the default, or a plain override).</summary>
    /// <param name="field">The field.</param>
    /// <returns>True when restorable.</returns>
    public static bool IsFormatRestorable(ScheduleField field)
    {
        if (!HasSpec(field))
        {
            return true;
        }

        // ScheduleField.GetFormatOptions / FormatOptions.UseDefault: since Revit 2014. RoundingMethod: since 2016.
        FormatOptions options = field.GetFormatOptions();
        return options.UseDefault || options.RoundingMethod == RoundingMethod.Nearest;
    }

    private static bool HasSpec(ScheduleField field) => !string.IsNullOrEmpty(field.GetSpecTypeId().TypeId);

    private static JsonObject? CaptureFormat(ScheduleField field)
    {
        if (!HasSpec(field))
        {
            return null;
        }

        FormatOptions options = field.GetFormatOptions();
        if (options.UseDefault)
        {
            return new JsonObject { ["default"] = true };
        }

        return new JsonObject
        {
            ["default"] = false,
            ["unit"] = options.GetUnitTypeId().TypeId,
            ["symbol"] = options.GetSymbolTypeId().TypeId,
            ["accuracy"] = options.Accuracy,
            ["trailing"] = options.SuppressTrailingZeros,
            ["leading"] = options.SuppressLeadingZeros,
            ["grouping"] = options.UseDigitGrouping,
            ["plus"] = options.UsePlusPrefix,
            ["spaces"] = options.SuppressSpaces,
        };
    }

    private static void RestoreFormat(ScheduleField field, JsonObject? format)
    {
        if (format is null || (bool)format["default"]! || !HasSpec(field))
        {
            return;
        }

        string symbol = (string?)format["symbol"] ?? string.Empty;
        var options = new FormatOptions(new ForgeTypeId((string)format["unit"]!));
        if (symbol.Length > 0 && options.CanHaveSymbol())
        {
            options.SetSymbolTypeId(new ForgeTypeId(symbol));
        }

        options.Accuracy = (double)format["accuracy"]!;
        options.SuppressTrailingZeros = (bool)format["trailing"]!;
        options.SuppressLeadingZeros = (bool)format["leading"]!;
        options.UseDigitGrouping = (bool)format["grouping"]!;
        options.SuppressSpaces = (bool)format["spaces"]!;
        if (options.CanUsePlusPrefix())
        {
            options.UsePlusPrefix = (bool)format["plus"]!;
        }

        field.SetFormatOptions(options);
    }

    /// <summary>Builds the undo operation restoring the current definition of a schedule.</summary>
    /// <param name="schedule">The schedule.</param>
    /// <returns>The undo operation.</returns>
    public static UndoOperation CaptureOperation(ViewSchedule schedule) =>
        new(
            RevitElements.ToInt64(schedule.Id),
            schedule.UniqueId,
            UndoOperationKind.RestoreScheduleDefinition,
            ParameterKey: DefinitionKey,
            StringValue: Capture(schedule).ToJsonString());

    /// <summary>Restores a schedule definition captured by <see cref="Capture"/>. Runs inside the undo transaction.</summary>
    /// <param name="element">The schedule.</param>
    /// <param name="operation">The undo operation.</param>
    public static void Undo(Element element, UndoOperation operation)
    {
        if (element is not ViewSchedule schedule || operation.StringValue is null || JsonNode.Parse(operation.StringValue) is not JsonObject state)
        {
            return;
        }

        ScheduleDefinition definition = schedule.Definition;
        var saved = (JsonArray)state["fields"]!;
        var savedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonNode? node in saved)
        {
            savedKeys.Add(Key((ScheduleFieldType)(int)node!["type"]!, new ElementId((long)node["param"]!)));
        }

        // Filters and sort keys reference fields: clear them first, they are rebuilt at the end.
        definition.ClearFilters();
        definition.ClearSortGroupFields();

        for (int i = definition.GetFieldCount() - 1; i >= 0; i--)
        {
            ScheduleField field = definition.GetField(i);
            if (!savedKeys.Contains(Key(field)) && IsRestorable(field.FieldType))
            {
                definition.RemoveField(field.FieldId);
            }
        }

        // Calculated, percentage, combined and custom fields all have the parameter id -1: they are matched by key, then by
        // name, then by their order of appearance, and a field is never taken twice.
        var currentByKey = new Dictionary<string, List<ScheduleField>>(StringComparer.Ordinal);
        for (int i = 0; i < definition.GetFieldCount(); i++)
        {
            ScheduleField field = definition.GetField(i);
            string fieldKey = Key(field);
            if (!currentByKey.TryGetValue(fieldKey, out List<ScheduleField>? list))
            {
                list = [];
                currentByKey[fieldKey] = list;
            }

            list.Add(field);
        }

        var taken = new HashSet<ScheduleFieldId>();
        var ordered = new List<ScheduleField>(saved.Count);
        foreach (JsonNode? node in saved)
        {
            var type = (ScheduleFieldType)(int)node!["type"]!;
            long parameter = (long)node["param"]!;
            string key = Key(type, new ElementId(parameter));
            string? savedName = (string?)node["name"];
            ScheduleField? field = null;
            if (currentByKey.TryGetValue(key, out List<ScheduleField>? candidates))
            {
                field = candidates.FirstOrDefault(f => !taken.Contains(f.FieldId) && savedName is not null && string.Equals(f.GetName(), savedName, StringComparison.Ordinal))
                    ?? candidates.FirstOrDefault(f => !taken.Contains(f.FieldId));
            }

            if (field is null)
            {
                if (!IsRestorable(type))
                {
                    throw new BimproxyException(
                        ErrorCodes.UndoConflict,
                        "A calculated field of this schedule no longer exists and cannot be recreated.",
                        UndoConflictEvaluator.CtrlZHint);
                }

                // ScheduleDefinition.AddField(SchedulableField): since Revit 2013.
                field = definition.AddField(parameter == -1 ? new SchedulableField(type) : new SchedulableField(type, new ElementId(parameter)));
                if (!currentByKey.TryGetValue(key, out List<ScheduleField>? added))
                {
                    added = [];
                    currentByKey[key] = added;
                }

                added.Add(field);
            }

            taken.Add(field.FieldId);
            ordered.Add(field);
        }

        // Fields that are not in the captured state (calculated ones added since) keep their place after the others.
        var orderIds = ordered.Select(f => f.FieldId).ToList();
        for (int i = 0; i < definition.GetFieldCount(); i++)
        {
            ScheduleFieldId id = definition.GetFieldId(i);
            if (!orderIds.Contains(id))
            {
                orderIds.Add(id);
            }
        }

        definition.SetFieldOrder(orderIds);

        for (int i = 0; i < saved.Count; i++)
        {
            JsonNode node = saved[i]!;
            ScheduleField field = ordered[i];
            field.ColumnHeading = (string)node["heading"]!;
            field.IsHidden = (bool)node["hidden"]!;
            field.SheetColumnWidth = (double)node["width"]!;
            field.HorizontalAlignment = (ScheduleHorizontalAlignment)(int)node["align"]!;
            var display = (ScheduleFieldDisplayType)(int)node["display"]!;
            if (field.DisplayType != display)
            {
                field.DisplayType = display;
            }

            RestoreFormat(field, node["format"] as JsonObject);
        }

        definition.IsItemized = (bool)state["itemized"]!;
        // Revit refuses the count and title of the grand total row while that row is hidden: show it, restore the details, then hide it again.
        definition.ShowGrandTotal = true;
        definition.ShowGrandTotalCount = (bool)state["grandTotalCount"]!;
        definition.ShowGrandTotalTitle = true;
        definition.GrandTotalTitle = (string?)state["grandTitle"] ?? string.Empty;
        definition.ShowGrandTotalTitle = (bool)state["grandTotalTitle"]!;
        definition.ShowGrandTotal = (bool)state["grandTotal"]!;

        foreach (JsonNode? node in (JsonArray)state["filters"]!)
        {
            ScheduleFieldId fieldId = ordered[(int)node!["field"]!].FieldId;
            var type = (ScheduleFilterType)(int)node["op"]!;
            ScheduleFilter filter = (string)node["kind"]! switch
            {
                "s" => new ScheduleFilter(fieldId, type, (string)node["s"]!),
                "d" => new ScheduleFilter(fieldId, type, (double)node["d"]!),
                "i" => new ScheduleFilter(fieldId, type, (int)node["i"]!),
                "e" => new ScheduleFilter(fieldId, type, new ElementId((long)node["e"]!)),
                _ => new ScheduleFilter(fieldId, type),
            };
            definition.AddFilter(filter);
        }

        foreach (JsonNode? node in (JsonArray)state["sorts"]!)
        {
            var sort = new ScheduleSortGroupField(ordered[(int)node!["field"]!].FieldId, (ScheduleSortOrder)(int)node["order"]!)
            {
                ShowHeader = (bool)node["header"]!,
                ShowFooter = (bool)node["footer"]!,
                ShowBlankLine = (bool)node["blank"]!,
            };
            if (sort.ShowFooter)
            {
                sort.ShowFooterCount = (bool)node["footerCount"]!;
                sort.ShowFooterTitle = (bool)node["footerTitle"]!;
            }

            definition.AddSortGroupField(sort);
        }
    }
}
