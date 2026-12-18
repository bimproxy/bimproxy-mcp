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
using BIMproxy.Core.Schedules;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Schedules;

/// <summary>Handler for <c>create_schedule</c> (schedules, Write): creates a schedule of any kind with fields.</summary>
public sealed class CreateScheduleHandler : RevitWriteHandler<CreateScheduleRequest, CreateScheduleResult>
{
    private const int MaxFields = 30;
    private const int MaxFilters = 8;
    private const int MaxSortKeys = 4;

    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;
    private readonly ParameterCatalog _parameters;

    /// <summary>Initializes a new instance.</summary>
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
            Summary: string.Format(CultureInfo.InvariantCulture, "Create {0} with {1} field(s).", Describe(validated), context.Request.Fields.Count));
    }

    /// <inheritdoc />
    protected override CreateScheduleResult Apply(WriteContext<CreateScheduleRequest> context)
    {
        Document document = context.Document.Document;
        CreateScheduleRequest request = context.Request;
        Validated validated = Validate(document, request);

        (ViewSchedule schedule, List<ScheduleField> fields) = context.Transaction("BIMproxy: create schedule", () =>
        {
            ViewSchedule created = Create(document, validated);
            ViewWriteHelpers.SetViewName(created, validated.Name);

            // New schedules may show the first phase; show the last one, where current work is modelled.
            if (ScheduleKindRules.HasPhase(validated.Kind) && document.Phases.Size > 0 && created.get_Parameter(BuiltInParameter.VIEW_PHASE) is { IsReadOnly: false } phase)
            {
                if (!phase.Set(document.Phases.get_Item(document.Phases.Size - 1).Id))
                {
                    context.Warn("phase_not_set", "Revit kept the default phase of the schedule: it could not be set to the last phase.");
                }
            }

            ScheduleDefinition definition = created.Definition;
            IList<SchedulableField> available = definition.GetSchedulableFields();

            // Some kinds start with fields (a key schedule has its key name): reuse them instead of adding them twice.
            var initial = new Dictionary<string, ScheduleField>(StringComparer.Ordinal);
            foreach (ScheduleField field in Fields(definition))
            {
                initial[ScheduleDefinitionSupport.Key(field)] = field;
            }

            var used = new HashSet<string>(StringComparer.Ordinal);
            var byInput = new Dictionary<string, ScheduleField>(StringComparer.OrdinalIgnoreCase);
            foreach (string input in request.Fields)
            {
                SchedulableField match = FindField(document, available, input);
                string key = ScheduleDefinitionSupport.Key(match);
                if (byInput.ContainsKey(input) || !used.Add(key))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "A field is listed twice.", "List each field once in 'fields'.", ErrorDetails.Technical(("field", input)));
                }

                byInput[input] = initial.TryGetValue(key, out ScheduleField? existing) ? existing : definition.AddField(match);
            }

            foreach (ScheduleFilterSpec filter in request.Filters ?? [])
            {
                ScheduleField field = FieldFor(byInput, filter.Field, "filters");
                ScheduleDefinitionSupport.EnsureNoTextOracle(document, context.Egress, field, filter.Operator, filter.Value);
                definition.AddFilter(BuildFilter(field, filter));
            }

            foreach (ScheduleSortSpec sort in request.Sort ?? [])
            {
                ScheduleField field = FieldFor(byInput, sort.Field, "sort");
                ScheduleDefinitionSupport.EnsureSortAllowed(document, context.Egress, field);
                if (!definition.CanSortByField(field.FieldId))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "This field cannot be used to sort.", "Sort by another field.", ErrorDetails.Technical(("field", sort.Field)));
                }

                var key = new ScheduleSortGroupField(field.FieldId, sort.Descending ? ScheduleSortOrder.Descending : ScheduleSortOrder.Ascending)
                {
                    ShowHeader = sort.Group,
                };
                definition.AddSortGroupField(key);
            }

            // A key schedule lists every key: Revit refuses to set itemization on it.
            if (!definition.IsKeySchedule)
            {
                definition.IsItemized = request.Itemize ?? true;
            }
            else if (request.Itemize == false)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A key schedule is always itemized.", "Omit 'itemize' for a key schedule.");
            }

            return (created, Fields(definition));
        });

        context.RecordCreated(schedule);
        context.RecordChange(schedule.Id, "name", before: null, after: ParameterData.FromText(_text.Create(schedule.Name, DataClass.FreeText)));

        BuiltInCategory category = validated.Category ?? (BuiltInCategory)RevitElements.ToInt64(schedule.Definition.CategoryId);
        return new CreateScheduleResult(
            RevitElements.ToRef(schedule),
            _text.Create(schedule.Name, DataClass.Technical),
            _categories.ToRef(category, _text),
            fields.Select(f => new ScheduleColumn(
                _text.Create(f.ColumnHeading, DataClass.Technical),
                ToBuiltInName(f.ParameterId))).ToList(),
            request.Filters?.Count ?? 0,
            request.Sort?.Count ?? 0,
            validated.Kind == ScheduleKind.Key ? _text.Create(schedule.KeyScheduleParameterName, DataClass.Technical) : null);
    }

    private static ViewSchedule Create(Document document, Validated validated) => validated.Kind switch
    {
        ScheduleKind.Key => ViewSchedule.CreateKeySchedule(document, new ElementId(validated.Category!.Value)),
        ScheduleKind.MaterialTakeoff => ViewSchedule.CreateMaterialTakeoff(document, new ElementId(validated.Category!.Value)),
        ScheduleKind.SheetList => ViewSchedule.CreateSheetList(document),
        ScheduleKind.NoteBlock => ViewSchedule.CreateNoteBlock(document, validated.Family!),
        ScheduleKind.Revision => ViewSchedule.CreateRevisionSchedule(document),
        _ => ViewSchedule.CreateSchedule(document, new ElementId(validated.Category!.Value)),
    };

    private static List<ScheduleField> Fields(ScheduleDefinition definition) =>
        definition.GetFieldOrder().Select(id => definition.GetField(id)).ToList();

    private static string Describe(Validated validated) => validated.Kind switch
    {
        ScheduleKind.Key => "a key schedule of " + validated.Category,
        ScheduleKind.MaterialTakeoff => "a material takeoff of " + validated.Category,
        ScheduleKind.SheetList => "a sheet list",
        ScheduleKind.NoteBlock => "a note block",
        ScheduleKind.Revision => "a revision schedule",
        _ => "a schedule of " + validated.Category,
    };

    private Validated Validate(Document document, CreateScheduleRequest request)
    {
        ScheduleKind kind = ScheduleKindRules.Validate(request.Kind, request.Category, request.Family, (request.Filters?.Count ?? 0) > 0);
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

        if (kind == ScheduleKind.Revision ? !IsTitleBlockFamily(document) : document.IsFamilyDocument)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                kind == ScheduleKind.Revision ? "A revision schedule is created in a title block family document." : "This schedule kind is created in a project document.",
                kind == ScheduleKind.Revision ? "Open the title block family with open_document and target it, or choose another kind." : "Target a project document.");
        }

        BuiltInCategory? category = ScheduleKindRules.TakesCategory(kind) ? ResolveCategory(kind, request.Category!) : null;
        ElementId? family = kind == ScheduleKind.NoteBlock ? FindNoteBlockFamily(document, request.Family!) : null;

        using var collector = new FilteredElementCollector(document);
        if (collector.OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Another schedule already uses that name.",
                "Choose a unique schedule name (call list_views to see existing schedules).");
        }

        return new Validated(kind, category, family, name);
    }

    private BuiltInCategory ResolveCategory(ScheduleKind kind, string input)
    {
        BuiltInCategory category = _categories.ResolveOrThrow(input);
        var id = new ElementId(category);
        (bool valid, string hint) = kind switch
        {
            ScheduleKind.Key => (ViewSchedule.IsValidCategoryForKeySchedule(id), "Choose a category that takes key schedules, such as OST_Rooms, OST_Doors or OST_Walls."),
            ScheduleKind.MaterialTakeoff => (ViewSchedule.IsValidCategoryForMaterialTakeoff(id), "Choose a category with materials, such as OST_Walls, OST_Floors or OST_Roofs."),
            _ => (ViewSchedule.IsValidCategoryForSchedule(id), "Choose a model category such as OST_Doors, OST_Windows, OST_Walls or OST_Rooms."),
        };

        if (!valid)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This category cannot be used for this schedule kind.",
                hint,
                ErrorDetails.Technical(("category", category.ToString())));
        }

        return category;
    }

    private static ElementId FindNoteBlockFamily(Document document, string input)
    {
        string trimmed = input.Trim();
        List<Element> families = ViewSchedule.GetValidFamiliesForNoteBlock(document)
            .Select(id => document.GetElement(id))
            .Where(f => f is not null)
            .ToList();
        Element? match = families.FirstOrDefault(f => string.Equals(f.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match.Id;
        }

        string sample = string.Join(", ", families.Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal).Take(60));
        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "No generic annotation family of that name can make a note block.",
            families.Count == 0 ? "Load a generic annotation family first (load_family)." : "Use one of the families listed in 'details.available'.",
            ErrorDetails.Technical(("family", trimmed), ("available", sample)));
    }

    private static bool IsTitleBlockFamily(Document document) =>
        document.IsFamilyDocument && document.OwnerFamily?.FamilyCategory?.BuiltInCategory == BuiltInCategory.OST_TitleBlocks;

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

    private sealed record Validated(ScheduleKind Kind, BuiltInCategory? Category, ElementId? Family, string Name);
}
