// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Schedules;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Schedules;

/// <summary>Handler for <c>edit_schedule</c> (schedules, Write): fields, filters, sort keys.</summary>
public sealed class EditScheduleHandler : RevitWriteHandler<EditScheduleRequest, EditScheduleResult>
{
    private const int MaxChanges = 50;
    private const int MaxFilters = 8;
    private const int MaxSortKeys = 4;

    private readonly ModelTextFactory _text;
    private readonly ParameterCatalog _parameters;

    /// <summary>Initializes a new instance.</summary>
    public EditScheduleHandler(ToolHandlerServices services, ModelTextFactory text, ParameterCatalog parameters)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ScheduleDefinitionTools.Edit;

    /// <inheritdoc />
    protected override JsonTypeInfo<EditScheduleRequest> RequestTypeInfo => ContractsJsonContext.Default.EditScheduleRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<EditScheduleResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultEditScheduleResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<EditScheduleRequest> context)
    {
        _ = ScheduleDefinitionSupport.GetSchedule(context.Document.Document, context.Request.ScheduleId);
        ValidateRequest(context.Request);
        return new WritePlan(
            CreateCount: 0,
            ModifyCount: 1,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Edit a schedule with {0} change(s).", context.Request.Changes.Count));
    }

    /// <inheritdoc />
    protected override EditScheduleResult Apply(WriteContext<EditScheduleRequest> context)
    {
        Document document = context.Document.Document;
        EditScheduleRequest request = context.Request;
        ValidateRequest(request);
        ViewSchedule schedule = ScheduleDefinitionSupport.GetSchedule(document, request.ScheduleId);
        ScheduleDefinition definition = schedule.Definition;

        context.RecordUndoOperation(ScheduleDefinitionSupport.CaptureOperation(schedule));
        string before = Describe(definition);

        // One transaction: a change that fails rolls back every change of the call.
        context.Transaction("BIMproxy: edit schedule", () =>
        {
            for (int i = 0; i < request.Changes.Count; i++)
            {
                ScheduleChange change = request.Changes[i];
                try
                {
                    ApplyChange(document, schedule, definition, change, context.Egress);
                }
                catch (BimproxyException ex)
                {
                    throw new BimproxyException(
                        ex.Code,
                        string.Format(CultureInfo.InvariantCulture, "Change {0} ({1}): {2}", i, change.Action, ex.Message),
                        ex.Hint,
                        ex.Details);
                }
            }
        });

        context.RecordModified(schedule);
        context.RecordChange(schedule.Id, "definition", ParameterData.FromText(_text.Create(before, DataClass.Technical)), ParameterData.FromText(_text.Create(Describe(definition), DataClass.Technical)));
        return new EditScheduleResult(
            RevitElements.ToRef(schedule),
            _text.Create(schedule.Name, DataClass.Technical),
            request.Changes.Count,
            definition.GetFieldCount(),
            definition.GetFilterCount(),
            definition.GetSortGroupFieldCount(),
            definition.IsItemized);
    }

    private static string Describe(ScheduleDefinition definition) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "{0} field(s), {1} filter(s), {2} sort key(s), {3}",
            definition.GetFieldCount(),
            definition.GetFilterCount(),
            definition.GetSortGroupFieldCount(),
            definition.IsItemized ? "itemized" : "not itemized");

    private static void ValidateRequest(EditScheduleRequest request)
    {
        if (request.Changes is null || request.Changes.Count == 0 || request.Changes.Count > MaxChanges)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'changes' must list 1 to {0} changes.", MaxChanges),
                "Pass the changes in the order to apply them.");
        }

        for (int i = 0; i < request.Changes.Count; i++)
        {
            ScheduleChange change = request.Changes[i];
            try
            {
                ValidateChange(change);
            }
            catch (BimproxyException ex)
            {
                throw new BimproxyException(
                    ex.Code,
                    string.Format(CultureInfo.InvariantCulture, "Change {0} ({1}): {2}", i, change?.Action, ex.Message),
                    ex.Hint,
                    ex.Details);
            }
        }
    }

    private static void ValidateChange(ScheduleChange change)
    {
        if (change is null)
        {
            throw Invalid("A change is empty.", "Give an 'action' for every change.");
        }

        bool hasField = !string.IsNullOrWhiteSpace(change.Field) || change.FieldIndex is not null;
        switch (change.Action)
        {
            case "add_field":
                if (string.IsNullOrWhiteSpace(change.Field) && change.ParameterId is null)
                {
                    throw Invalid("add_field needs 'field' or 'parameterId'.", "Use a name or parameter id listed in 'available' by get_schedule_definition.");
                }

                if (change.Index is < 0)
                {
                    throw Invalid("'index' must not be negative.", "Use a position from 0.");
                }

                break;

            case "remove_field":
                RequireField(hasField);
                break;

            case "update_field":
                RequireField(hasField);
                if (change.Heading is null && change.Hidden is null && change.WidthMm is null && change.Alignment is null && change.DisplayType is null
                    && !ScheduleStyleSupport.HasStyle(change) && !ScheduleStyleSupport.HasUnitFormat(change))
                {
                    throw Invalid("update_field changes nothing.", "Pass 'heading', 'hidden', 'widthMm', 'alignment', 'displayType', a font or colour argument, or a unit argument.");
                }

                if (change.WidthMm is { } width && (width <= 0 || width > 2000))
                {
                    throw Invalid("'widthMm' must be between 0 and 2000.", "Pass the column width in millimetres.");
                }

                if (change.Alignment is not null && ScheduleDefinitionSupport.ParseAlignment(change.Alignment) is null)
                {
                    throw Invalid("Unknown 'alignment'.", "Use left, center or right.");
                }

                if (change.DisplayType is not null && ScheduleDefinitionSupport.ParseDisplay(change.DisplayType) is null)
                {
                    throw Invalid("Unknown 'displayType'.", "Use standard, totals, min, max or min_max.");
                }

                ScheduleStyleSupport.Validate(change);

                break;

            case "move_field":
                RequireField(hasField);
                if (change.Index is null or < 0)
                {
                    throw Invalid("move_field needs 'index' (the new position, from 0).", "Pass the position the field must take.");
                }

                break;

            case "add_filter":
                RequireField(hasField);
                if (ScheduleDefinitionSupport.ParseFilterType(change.Operator) is not { } type)
                {
                    throw Invalid("add_filter needs a valid 'operator'.", "Use equal, not_equal, greater, greater_or_equal, less, less_or_equal, contains, not_contains, begins_with, ends_with, has_value or has_no_value.");
                }

                if (type is not (ScheduleFilterType.HasValue or ScheduleFilterType.HasNoValue)
                    && (change.Value is not { } value || value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)))
                {
                    throw Invalid("add_filter needs a 'value' that is a string or a number.", "Pass 'value', or use has_value or has_no_value.");
                }

                break;

            case "remove_filter":
                if (change.FilterIndex is null && !hasField)
                {
                    throw Invalid("remove_filter needs 'filterIndex' or 'field'.", "Use an index of 'filters' from get_schedule_definition.");
                }

                break;

            case "add_sort":
                RequireField(hasField);
                if ((change.FooterCount == true || change.FooterTitle == true) && change.Footer != true)
                {
                    throw Invalid("'footerCount' and 'footerTitle' need 'footer'.", "Set 'footer' to true.");
                }

                break;

            case "remove_sort":
                if (change.SortIndex is null && !hasField)
                {
                    throw Invalid("remove_sort needs 'sortIndex' or 'field'.", "Use an index of 'sorts' from get_schedule_definition.");
                }

                break;

            case "set_itemize":
                if (change.Itemized is null)
                {
                    throw Invalid("set_itemize needs 'itemized'.", "Pass true or false.");
                }

                break;

            case "set_grand_totals":
                if (change.GrandTotals is null && change.GrandTotalCount is null && change.GrandTotalTitle is null)
                {
                    throw Invalid("set_grand_totals changes nothing.", "Pass 'grandTotals', 'grandTotalCount' or 'grandTotalTitle'.");
                }

                break;

            case "set_style":
                if (change.Target is not (ScheduleStyleSupport.TitleTarget or ScheduleStyleSupport.HeadingsTarget))
                {
                    throw Invalid("set_style needs 'target'.", "Use 'title' or 'headings'.");
                }

                if (!ScheduleStyleSupport.HasStyle(change))
                {
                    throw Invalid("set_style changes nothing.", "Pass fontName, fontSizePt, bold, italic, underline, textColor or backgroundColor.");
                }

                ScheduleStyleSupport.Validate(change);
                break;

            case "add_formula":
                throw Invalid(
                    "Revit cannot set the formula of a calculated field from a program: the formula would stay empty.",
                    "Create the calculated value in Revit (Schedule Properties > Fields > Calculated Value), or fill a project parameter with set_parameters and add it with add_field.");

            default:
                throw Invalid("Unknown 'action'.", "Use add_field, remove_field, update_field, move_field, add_filter, remove_filter, add_sort, remove_sort, set_itemize, set_grand_totals or set_style.");
        }
    }

    private static void RequireField(bool hasField)
    {
        if (!hasField)
        {
            throw Invalid("This action needs 'field' or 'fieldIndex'.", "Use a heading, name or built-in id, or an index of 'fields' from get_schedule_definition.");
        }
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);

    private static void Guard(Action action, string message, string hint)
    {
        try
        {
            action();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, message, hint, ex);
        }
    }

    private void ApplyChange(Document document, ViewSchedule schedule, ScheduleDefinition definition, ScheduleChange change, EgressFilter egress)
    {
        switch (change.Action)
        {
            case "add_field":
                AddField(document, definition, change);
                break;
            case "remove_field":
                RemoveField(definition, change);
                break;
            case "update_field":
                UpdateField(definition, change);
                break;
            case "move_field":
                MoveField(definition, change);
                break;
            case "add_filter":
                AddFilter(document, definition, change, egress);
                break;
            case "remove_filter":
                RemoveFilter(definition, change);
                break;
            case "add_sort":
                AddSort(document, definition, change, egress);
                break;
            case "remove_sort":
                RemoveSort(definition, change);
                break;
            case "set_itemize":
                definition.IsItemized = change.Itemized!.Value;
                break;
            case "set_grand_totals":
                SetGrandTotals(definition, change);
                break;
            case "set_style":
                ScheduleStyleSupport.ApplySectionStyle(schedule, change.Target!, change);
                break;
        }
    }

    private void AddField(Document document, ScheduleDefinition definition, ScheduleChange change)
    {
        IList<SchedulableField> available = definition.GetSchedulableFields();
        SchedulableField match = FindSchedulable(document, available, change);
        for (int i = 0; i < definition.GetFieldCount(); i++)
        {
            if (ScheduleDefinitionSupport.Key(definition.GetField(i)) == ScheduleDefinitionSupport.Key(match))
            {
                throw Invalid("This field is already in the schedule.", "Use update_field to change it, or pick another field.");
            }
        }

        int count = definition.GetFieldCount();
        if (change.Index is { } index && (index < 0 || index > count))
        {
            throw Invalid(string.Format(CultureInfo.InvariantCulture, "'index' {0} is outside 0 to {1}.", index, count), "Use a position from 0 to the number of fields.");
        }

        ScheduleField field = null!;
        Guard(
            () => field = change.Index is { } at ? definition.InsertField(match, at) : definition.AddField(match),
            "Revit refused to add this field.",
            "Pick a field listed in 'available' by get_schedule_definition.");
        if (change.Heading is not null)
        {
            field.ColumnHeading = change.Heading;
        }

        if (change.Hidden is { } hidden)
        {
            field.IsHidden = hidden;
        }
    }

    private SchedulableField FindSchedulable(Document document, IList<SchedulableField> available, ScheduleChange change)
    {
        List<SchedulableField> matches;
        string label;
        if (change.ParameterId is { } id)
        {
            label = id.ToString(CultureInfo.InvariantCulture);
            matches = available.Where(f => ScheduleDefinitionSupport.ParameterIdValue(f.ParameterId) == id).ToList();
        }
        else
        {
            label = (change.Field ?? string.Empty).Trim();
            matches = available.Where(f => string.Equals(f.GetName(document), label, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0 && _parameters.Resolve(label) is ResolvedName<BuiltInParameter> resolved)
            {
                long builtIn = (long)resolved.Entry.Key;
                matches = available.Where(f => ScheduleDefinitionSupport.ParameterIdValue(f.ParameterId) == builtIn).ToList();
            }
        }

        if (matches.Count > 1)
        {
            List<SchedulableField> instance = matches.Where(f => f.FieldType == ScheduleFieldType.Instance).ToList();
            if (instance.Count == 1)
            {
                matches = instance;
            }
        }

        if (matches.Count == 1)
        {
            return matches[0];
        }

        string sample = string.Join(", ", available.Select(f => f.GetName(document)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.Ordinal).Take(60));
        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            matches.Count == 0 ? "Unknown field for this schedule." : "Several fields have that name.",
            matches.Count == 0
                ? "Use one of the names in 'details.available', or a 'parameterId' from get_schedule_definition 'available'."
                : "Use 'parameterId' from get_schedule_definition 'available'.",
            ErrorDetails.Technical(("field", label), ("available", sample)));
    }

    private void RemoveField(ScheduleDefinition definition, ScheduleChange change)
    {
        (ScheduleField field, _) = ScheduleDefinitionSupport.FindField(definition, _parameters, change.Field, change.FieldIndex);
        if (!ScheduleDefinitionSupport.IsRestorable(field.FieldType))
        {
            throw Invalid("A calculated or combined field cannot be removed, it could not be restored by undo.", "Remove it in Revit, or hide it with update_field.");
        }

        if (!ScheduleDefinitionSupport.IsFormatRestorable(field))
        {
            throw Invalid("The number format of this field cannot be restored by undo.", "Hide the field with update_field, or remove it in Revit.");
        }

        for (int i = 0; i < definition.GetFilterCount(); i++)
        {
            if (definition.GetFilter(i).FieldId == field.FieldId)
            {
                throw Invalid("A filter uses this field.", "Remove the filter first (remove_filter), or hide the field with update_field.");
            }
        }

        for (int i = 0; i < definition.GetSortGroupFieldCount(); i++)
        {
            if (definition.GetSortGroupField(i).FieldId == field.FieldId)
            {
                throw Invalid("A sort or group key uses this field.", "Remove the key first (remove_sort), or hide the field with update_field.");
            }
        }

        ScheduleFieldId id = field.FieldId;
        Guard(() => definition.RemoveField(id), "Revit refused to remove this field.", "Another field depends on it (a calculated field).");
    }

    private void UpdateField(ScheduleDefinition definition, ScheduleChange change)
    {
        (ScheduleField field, _) = ScheduleDefinitionSupport.FindField(definition, _parameters, change.Field, change.FieldIndex);
        if (change.Heading is not null)
        {
            field.ColumnHeading = change.Heading;
        }

        if (change.Hidden is { } hidden)
        {
            field.IsHidden = hidden;
        }

        if (change.WidthMm is { } width)
        {
            field.SheetColumnWidth = width / 304.8;
        }

        if (ScheduleDefinitionSupport.ParseAlignment(change.Alignment) is { } alignment)
        {
            field.HorizontalAlignment = alignment;
        }

        if (ScheduleDefinitionSupport.ParseDisplay(change.DisplayType) is { } display && field.DisplayType != display)
        {
            if (display == ScheduleFieldDisplayType.Totals && !field.CanTotal())
            {
                throw Invalid("This field cannot be totalled (only numeric fields can).", "Use 'standard', or pick a numeric field.");
            }

            if (display is ScheduleFieldDisplayType.Min or ScheduleFieldDisplayType.Max or ScheduleFieldDisplayType.MinMax && !field.CanDisplayMinMax())
            {
                throw Invalid("This field cannot show a minimum or a maximum.", "Use 'standard' or 'totals'.");
            }

            Guard(() => field.DisplayType = display, "Revit refused this display type for this field.", "Use 'standard'.");
        }

        if (ScheduleStyleSupport.HasStyle(change))
        {
            TableCellStyle style = field.GetStyle();
            ScheduleStyleSupport.ApplyStyle(style, change);
            field.SetStyle(style);
        }

        if (ScheduleStyleSupport.HasUnitFormat(change))
        {
            Guard(() => ScheduleStyleSupport.ApplyUnitFormat(field, change), "Revit refused this unit format.", "Check the unit and rounding with manage_units (list with spec).");
        }
    }

    private void MoveField(ScheduleDefinition definition, ScheduleChange change)
    {
        (ScheduleField field, int from) = ScheduleDefinitionSupport.FindField(definition, _parameters, change.Field, change.FieldIndex);
        int count = definition.GetFieldCount();
        int to = change.Index!.Value;
        if (to >= count)
        {
            throw Invalid(string.Format(CultureInfo.InvariantCulture, "'index' {0} is outside 0 to {1}.", to, count - 1), "Use a position from 0 to the last field.");
        }

        if (to == from)
        {
            return;
        }

        List<ScheduleFieldId> order = Enumerable.Range(0, count).Select(definition.GetFieldId).ToList();
        order.RemoveAt(from);
        order.Insert(to, field.FieldId);
        Guard(() => definition.SetFieldOrder(order), "Revit refused to move this field.", "Check that the position is valid.");
    }

    private void AddFilter(Document document, ScheduleDefinition definition, ScheduleChange change, EgressFilter egress)
    {
        (ScheduleField field, _) = ScheduleDefinitionSupport.FindField(definition, _parameters, change.Field, change.FieldIndex);
        ScheduleDefinitionSupport.EnsureNoTextOracle(document, egress, field, change.Operator, change.Value);
        if (definition.GetFilterCount() >= MaxFilters)
        {
            throw Invalid(string.Format(CultureInfo.InvariantCulture, "A schedule has at most {0} filters.", MaxFilters), "Remove a filter first (remove_filter).");
        }

        ScheduleFilterType type = ScheduleDefinitionSupport.ParseFilterType(change.Operator)!.Value;
        Guard(
            () =>
            {
                // A whole number may be an integer value (yes/no, integer parameter) or a real one: try the integer first.
                if (IsWholeNumber(change.Value) && !IsMeasure(field))
                {
                    try
                    {
                        definition.AddFilter(BuildFilter(field, type, change.Value, asInteger: true));
                        return;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // The field stores real numbers: fall through to the real value.
                    }
                }

                definition.AddFilter(BuildFilter(field, type, change.Value, asInteger: false));
            },
            "Revit refused this filter for this field (wrong value type or operator).",
            "Use a text value for text fields and a number for numeric fields; numbers use metres, square metres, cubic metres or degrees.");
    }

    private static bool IsWholeNumber(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number } number && number.GetDouble() is var d && d == Math.Floor(d) && Math.Abs(d) < int.MaxValue;

    private static bool IsMeasure(ScheduleField field)
    {
        ForgeTypeId spec = field.GetSpecTypeId();
        return spec == SpecTypeId.Length || spec == SpecTypeId.Area || spec == SpecTypeId.Volume || spec == SpecTypeId.Angle;
    }

    private static ScheduleFilter BuildFilter(ScheduleField field, ScheduleFilterType type, JsonElement? value, bool asInteger)
    {
        if (type is ScheduleFilterType.HasValue or ScheduleFilterType.HasNoValue)
        {
            return new ScheduleFilter(field.FieldId, type);
        }

        JsonElement element = value!.Value;
        if (element.ValueKind == JsonValueKind.String)
        {
            return new ScheduleFilter(field.FieldId, type, element.GetString()!);
        }

        double number = element.GetDouble();
        return asInteger
            ? new ScheduleFilter(field.FieldId, type, (int)number)
            : new ScheduleFilter(field.FieldId, type, ScheduleDefinitionSupport.ToInternal(field.GetSpecTypeId(), number));
    }

    private void RemoveFilter(ScheduleDefinition definition, ScheduleChange change)
    {
        if (change.FilterIndex is { } index)
        {
            if (index < 0 || index >= definition.GetFilterCount())
            {
                throw Invalid(string.Format(CultureInfo.InvariantCulture, "'filterIndex' {0} is outside the {1} filters.", index, definition.GetFilterCount()), "Use an index of 'filters' from get_schedule_definition.");
            }

            definition.RemoveFilter(index);
            return;
        }

        (ScheduleField field, _) = ScheduleDefinitionSupport.FindField(definition, _parameters, change.Field, change.FieldIndex);
        bool removed = false;
        for (int i = definition.GetFilterCount() - 1; i >= 0; i--)
        {
            if (definition.GetFilter(i).FieldId == field.FieldId)
            {
                definition.RemoveFilter(i);
                removed = true;
            }
        }

        if (!removed)
        {
            throw Invalid("No filter uses this field.", "Use an index of 'filters' from get_schedule_definition.");
        }
    }

    private void AddSort(Document document, ScheduleDefinition definition, ScheduleChange change, EgressFilter egress)
    {
        (ScheduleField field, _) = ScheduleDefinitionSupport.FindField(definition, _parameters, change.Field, change.FieldIndex);
        ScheduleDefinitionSupport.EnsureSortAllowed(document, egress, field);
        if (definition.GetSortGroupFieldCount() >= MaxSortKeys)
        {
            throw Invalid(string.Format(CultureInfo.InvariantCulture, "A schedule has at most {0} sort keys.", MaxSortKeys), "Remove a key first (remove_sort).");
        }

        if (!definition.CanSortByField(field.FieldId))
        {
            throw Invalid("This field cannot be used to sort (count and percentage fields cannot).", "Sort by another field.");
        }

        for (int i = 0; i < definition.GetSortGroupFieldCount(); i++)
        {
            if (definition.GetSortGroupField(i).FieldId == field.FieldId)
            {
                throw Invalid("The schedule is already sorted by this field.", "Remove the key first (remove_sort) to change it.");
            }
        }

        Guard(
            () =>
            {
                var sort = new ScheduleSortGroupField(field.FieldId, change.Descending == true ? ScheduleSortOrder.Descending : ScheduleSortOrder.Ascending)
                {
                    ShowHeader = change.Header == true,
                    ShowBlankLine = change.BlankLine == true,
                };
                if (change.Footer == true)
                {
                    sort.ShowFooter = true;
                    sort.ShowFooterCount = change.FooterCount == true;
                    sort.ShowFooterTitle = change.FooterTitle == true;
                }

                definition.AddSortGroupField(sort);
            },
            "Revit refused this sort key.",
            "Check the options of the key (a footer needs a header or a group).");
    }

    private void RemoveSort(ScheduleDefinition definition, ScheduleChange change)
    {
        if (change.SortIndex is { } index)
        {
            if (index < 0 || index >= definition.GetSortGroupFieldCount())
            {
                throw Invalid(string.Format(CultureInfo.InvariantCulture, "'sortIndex' {0} is outside the {1} sort keys.", index, definition.GetSortGroupFieldCount()), "Use an index of 'sorts' from get_schedule_definition.");
            }

            definition.RemoveSortGroupField(index);
            return;
        }

        (ScheduleField field, _) = ScheduleDefinitionSupport.FindField(definition, _parameters, change.Field, change.FieldIndex);
        bool removed = false;
        for (int i = definition.GetSortGroupFieldCount() - 1; i >= 0; i--)
        {
            if (definition.GetSortGroupField(i).FieldId == field.FieldId)
            {
                definition.RemoveSortGroupField(i);
                removed = true;
            }
        }

        if (!removed)
        {
            throw Invalid("No sort key uses this field.", "Use an index of 'sorts' from get_schedule_definition.");
        }
    }

    private static void SetGrandTotals(ScheduleDefinition definition, ScheduleChange change)
    {
        if (change.GrandTotals is { } show)
        {
            definition.ShowGrandTotal = show;
        }

        if ((change.GrandTotalCount is not null || change.GrandTotalTitle is not null) && !definition.ShowGrandTotal)
        {
            throw Invalid("The grand total row is hidden.", "Set 'grandTotals' to true in the same change before setting its count or title.");
        }

        if (change.GrandTotalCount is { } count)
        {
            definition.ShowGrandTotalCount = count;
        }

        if (change.GrandTotalTitle is { } title)
        {
            definition.ShowGrandTotalTitle = true;
            definition.GrandTotalTitle = title;
            definition.ShowGrandTotalTitle = title.Length > 0;
        }
    }
}
