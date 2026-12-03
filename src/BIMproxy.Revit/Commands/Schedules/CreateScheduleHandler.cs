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
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Schedules;

/// <summary>Handler for <c>create_schedule</c> (schedules, Write): creates a schedule with fields, filters and sort keys.</summary>
public sealed class CreateScheduleHandler : RevitWriteHandler<CreateScheduleRequest, CreateScheduleResult>
{
    private const int MaxFields = 30;
    private const int MaxFilters = 8;
    private const int MaxSortKeys = 4;

    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;
    private readonly ParameterCatalog _parameters;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category resolver.</param>
    /// <param name="parameters">Parameter resolver.</param>
    public CreateScheduleHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories, ParameterCatalog parameters)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ScheduleTools.CreateSchedule;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateScheduleRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateScheduleRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateScheduleResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateScheduleResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateScheduleRequest> context)
    {
        Validated validated = Validate(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: 1,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Create a schedule of {0} with {1} field(s).", validated.Category, context.Request.Fields.Count));
    }

    /// <inheritdoc />
    protected override CreateScheduleResult Apply(WriteContext<CreateScheduleRequest> context)
    {
        Document document = context.Document.Document;
        CreateScheduleRequest request = context.Request;
        Validated validated = Validate(document, request);

        (ViewSchedule schedule, List<ScheduleField> fields) = context.Transaction("BIMproxy: create schedule", () =>
        {
            // ViewSchedule.CreateSchedule: since Revit 2014.
            ViewSchedule created = ViewSchedule.CreateSchedule(document, new ElementId(validated.Category));
            ViewWriteHelpers.SetViewName(created, validated.Name);

            // New schedules may show the first phase; show the last one, where current work is modelled (as the plans do).
            if (document.Phases.Size > 0 && created.get_Parameter(BuiltInParameter.VIEW_PHASE) is { IsReadOnly: false } phase)
            {
                if (!phase.Set(document.Phases.get_Item(document.Phases.Size - 1).Id))
                {
                    context.Warn("phase_not_set", "Revit kept the default phase of the schedule: it could not be set to the last phase.");
                }
            }

            ScheduleDefinition definition = created.Definition;
            IList<SchedulableField> available = definition.GetSchedulableFields();
            var added = new List<ScheduleField>(request.Fields.Count);
            var byInput = new Dictionary<string, ScheduleField>(StringComparer.OrdinalIgnoreCase);
            foreach (string input in request.Fields)
            {
                SchedulableField match = FindField(document, available, input);
                if (byInput.ContainsKey(input))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "A field is listed twice.", "List each field once in 'fields'.", ErrorDetails.Technical(("field", input)));
                }

                ScheduleField field = definition.AddField(match);
                added.Add(field);
                byInput[input] = field;
            }

            foreach (ScheduleFilterSpec filter in request.Filters ?? [])
            {
                ScheduleField field = FieldFor(byInput, filter.Field, "filters");
                definition.AddFilter(BuildFilter(field, filter));
            }

            foreach (ScheduleSortSpec sort in request.Sort ?? [])
            {
                ScheduleField field = FieldFor(byInput, sort.Field, "sort");
                var key = new ScheduleSortGroupField(field.FieldId, sort.Descending ? ScheduleSortOrder.Descending : ScheduleSortOrder.Ascending)
                {
                    ShowHeader = sort.Group,
                };
                definition.AddSortGroupField(key);
            }

            definition.IsItemized = request.Itemize ?? true;
            return (created, added);
        });

        context.RecordCreated(schedule);
        context.RecordChange(schedule.Id, "name", before: null, after: ParameterData.FromText(_text.Create(schedule.Name, DataClass.FreeText)));

        return new CreateScheduleResult(
            RevitElements.ToRef(schedule),
            _text.Create(schedule.Name, DataClass.Technical),
            _categories.ToRef(validated.Category, _text),
            fields.Select(f => new ScheduleColumn(
                _text.Create(f.ColumnHeading, DataClass.Technical),
                ToBuiltInName(f.ParameterId))).ToList(),
            request.Filters?.Count ?? 0,
            request.Sort?.Count ?? 0);
    }

    private Validated Validate(Document document, CreateScheduleRequest request)
    {
        BuiltInCategory category = _categories.ResolveOrThrow(request.Category);
        string name = ViewWriteHelpers.ValidateViewName(request.Name);
        if (request.Fields is null || request.Fields.Count == 0 || request.Fields.Count > MaxFields)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'fields' must list 1 to {0} fields.", MaxFields),
                "Pass the columns of the schedule, for example [\"Mark\", \"Level\", \"Width\"].");
        }

        if ((request.Filters?.Count ?? 0) > MaxFilters || (request.Sort?.Count ?? 0) > MaxSortKeys)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "At most {0} filters and {1} sort keys.", MaxFilters, MaxSortKeys),
                "Reduce the number of filters or sort keys.");
        }

        // ViewSchedule.IsValidCategoryForSchedule: since Revit 2014.
        if (!ViewSchedule.IsValidCategoryForSchedule(new ElementId(category)))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This category cannot be scheduled.",
                "Choose a model category such as OST_Doors, OST_Windows, OST_Walls or OST_Rooms.",
                ErrorDetails.Technical(("category", category.ToString())));
        }

        using var collector = new FilteredElementCollector(document);
        if (collector.OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Another schedule already uses that name.",
                "Choose a unique schedule name (call list_views to see existing schedules).");
        }

        return new Validated(category, name);
    }

    private SchedulableField FindField(Document document, IList<SchedulableField> available, string input)
    {
        string trimmed = input?.Trim() ?? string.Empty;
        SchedulableField? byName = available.FirstOrDefault(f => string.Equals(f.GetName(document), trimmed, StringComparison.OrdinalIgnoreCase));
        if (byName is not null)
        {
            return byName;
        }

        if (_parameters.Resolve(trimmed) is ResolvedName<BuiltInParameter> resolved)
        {
            BuiltInParameter builtIn = resolved.Entry.Key;
            SchedulableField? byId = available.FirstOrDefault(f => RevitElements.ToInt64(f.ParameterId) == (long)builtIn);
            if (byId is not null)
            {
                return byId;
            }
        }

        string sample = string.Join(", ", available.Select(f => f.GetName(document)).OrderBy(n => n, StringComparer.Ordinal).Take(60));
        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Unknown field for this category.",
            "Use one of the available fields listed in 'details.available'.",
            ErrorDetails.Technical(("field", trimmed), ("available", sample)));
    }

    private static ScheduleField FieldFor(Dictionary<string, ScheduleField> byInput, string field, string where)
    {
        if (field is not null && byInput.TryGetValue(field.Trim(), out ScheduleField? match))
        {
            return match;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "A filter or sort key names a field that is not in 'fields'.",
            "Add the field to 'fields' and use exactly the same text in '" + where + "'.",
            ErrorDetails.Technical(("field", field ?? string.Empty)));
    }

    private static ScheduleFilter BuildFilter(ScheduleField field, ScheduleFilterSpec spec)
    {
        ScheduleFilterType type = spec.Operator switch
        {
            "equals" => ScheduleFilterType.Equal,
            "notEquals" => ScheduleFilterType.NotEqual,
            "greaterThan" => ScheduleFilterType.GreaterThan,
            "greaterOrEqual" => ScheduleFilterType.GreaterThanOrEqual,
            "lessThan" => ScheduleFilterType.LessThan,
            "lessOrEqual" => ScheduleFilterType.LessThanOrEqual,
            "contains" => ScheduleFilterType.Contains,
            "notContains" => ScheduleFilterType.NotContains,
            "beginsWith" => ScheduleFilterType.BeginsWith,
            "endsWith" => ScheduleFilterType.EndsWith,
            "hasValue" => ScheduleFilterType.HasValue,
            "hasNoValue" => ScheduleFilterType.HasNoValue,
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown filter operator.", "Use equals, notEquals, greaterThan, greaterOrEqual, lessThan, lessOrEqual, contains, notContains, beginsWith, endsWith, hasValue or hasNoValue."),
        };

        try
        {
            if (type is ScheduleFilterType.HasValue or ScheduleFilterType.HasNoValue)
            {
                return new ScheduleFilter(field.FieldId, type);
            }

            JsonElement value = spec.Value ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The filter needs a 'value'.", "Pass a string or a number in 'value'.");
            return value.ValueKind switch
            {
                JsonValueKind.String => new ScheduleFilter(field.FieldId, type, value.GetString()!),
                JsonValueKind.Number => new ScheduleFilter(field.FieldId, type, ToInternal(field, value.GetDouble())),
                _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "The filter 'value' must be a string or a number.", "Pass a string or a number in 'value'."),
            };
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused this filter for this field (wrong value type or operator).",
                "Use a text value for text fields and a number for numeric fields; numbers use metres, square metres, cubic metres or degrees.",
                ex);
        }
    }

    private static double ToInternal(ScheduleField field, double value)
    {
        ForgeTypeId spec = field.GetSpecTypeId();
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

    private static string? ToBuiltInName(ElementId parameterId)
    {
        long id = RevitElements.ToInt64(parameterId);
        return id < 0 && Enum.IsDefined(typeof(BuiltInParameter), (BuiltInParameter)id) ? ((BuiltInParameter)id).ToString() : null;
    }

    private sealed record Validated(BuiltInCategory Category, string Name);
}
