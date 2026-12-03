// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Schedules;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Schedules;

/// <summary>Handler for <c>get_schedule_definition</c> (schedules, Read): fields, filters, sort keys and totals of a schedule.</summary>
public sealed class GetScheduleDefinitionHandler : RevitToolHandler<GetScheduleDefinitionRequest, GetScheduleDefinitionResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public GetScheduleDefinitionHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ScheduleDefinitionTools.GetDefinition;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetScheduleDefinitionRequest> RequestTypeInfo => ContractsJsonContext.Default.GetScheduleDefinitionRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetScheduleDefinitionResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetScheduleDefinitionResult;

    /// <inheritdoc />
    protected override GetScheduleDefinitionResult Execute(ToolCall<GetScheduleDefinitionRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        ViewSchedule schedule = ScheduleDefinitionSupport.GetSchedule(document, toolCall.Request.ScheduleId);
        ScheduleDefinition definition = schedule.Definition;

        int fieldCount = definition.GetFieldCount();
        var fields = new List<ScheduleFieldInfo>(fieldCount);
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < fieldCount; i++)
        {
            ScheduleField field = definition.GetField(i);
            _ = used.Add(ScheduleDefinitionSupport.Key(field));
            long parameterId = ScheduleDefinitionSupport.ParameterIdValue(field.ParameterId);
            fields.Add(new ScheduleFieldInfo(
                i,
                _text.Create(field.GetName(), DataClass.Technical),
                _text.Create(field.ColumnHeading, DataClass.Technical),
                ScheduleDefinitionSupport.BuiltInName(field.ParameterId),
                parameterId == -1 ? null : parameterId,
                ScheduleDefinitionSupport.TypeName(field.FieldType),
                field.IsHidden,
                ScheduleDefinitionSupport.WidthMm(field),
                ScheduleDefinitionSupport.AlignmentName(field.HorizontalAlignment),
                ScheduleDefinitionSupport.DisplayName(field.DisplayType),
                field.IsCalculatedField,
                field.CanTotal(),
                PercentageOfIndex(definition, field)));
        }

        var filters = new List<ScheduleFilterInfo>();
        for (int i = 0; i < definition.GetFilterCount(); i++)
        {
            ScheduleFilter filter = definition.GetFilter(i);
            int fieldIndex = definition.GetFieldIndex(filter.FieldId);
            string? value = ScheduleDefinitionSupport.FilterValueText(definition, filter);
            filters.Add(new ScheduleFilterInfo(
                i,
                fieldIndex,
                _text.Create(definition.GetField(filter.FieldId).ColumnHeading, DataClass.Technical),
                ScheduleDefinitionSupport.FilterName(filter.FilterType),
                value is null ? null : _text.Create(value, DataClass.FreeText)));
        }

        var sorts = new List<ScheduleSortInfo>();
        for (int i = 0; i < definition.GetSortGroupFieldCount(); i++)
        {
            ScheduleSortGroupField sort = definition.GetSortGroupField(i);
            sorts.Add(new ScheduleSortInfo(
                i,
                definition.GetFieldIndex(sort.FieldId),
                _text.Create(definition.GetField(sort.FieldId).ColumnHeading, DataClass.Technical),
                sort.SortOrder == ScheduleSortOrder.Ascending,
                sort.ShowHeader,
                sort.ShowFooter,
                sort.ShowFooterCount,
                sort.ShowFooterTitle,
                sort.ShowBlankLine));
        }

        // ScheduleDefinition.GetSchedulableFields / SchedulableField.GetName: since Revit 2013.
        List<(string Name, SchedulableField Field)> available = definition.GetSchedulableFields()
            .Where(f => !used.Contains(ScheduleDefinitionSupport.Key(f)))
            .Select(f => (Name: f.GetName(document), Field: f))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => ScheduleDefinitionSupport.ParameterIdValue(f.Field.ParameterId))
            .ToList();
        Page<SchedulableFieldInfo> page = Paginator.Paginate(
            available,
            window,
            f =>
            {
                long id = ScheduleDefinitionSupport.ParameterIdValue(f.Field.ParameterId);
                return new SchedulableFieldInfo(
                    _text.Create(f.Name, DataClass.Technical),
                    ScheduleDefinitionSupport.BuiltInName(f.Field.ParameterId),
                    id == -1 ? null : id,
                    ScheduleDefinitionSupport.TypeName(f.Field.FieldType));
            });

        CategoryRef? category = Category.GetCategory(document, definition.CategoryId) is { } scheduled
            ? CategoryCatalog.ToRef(scheduled, _text)
            : null;
        return new GetScheduleDefinitionResult(
            RevitElements.ToRef(schedule),
            _text.Create(schedule.Name, DataClass.Technical),
            category,
            definition.IsItemized,
            definition.ShowGrandTotal,
            definition.ShowGrandTotalCount,
            _text.Create(definition.GrandTotalTitle ?? string.Empty, DataClass.Technical),
            fields,
            filters,
            sorts,
            page.Items,
            page.TotalCount,
            page.NextCursor);
    }

    private static int? PercentageOfIndex(ScheduleDefinition definition, ScheduleField field)
    {
        if (field.FieldType != ScheduleFieldType.Percentage)
        {
            return null;
        }

        // ScheduleField.PercentageOf (since Revit 2013) is the id of the field the percentage refers to.
        ScheduleFieldId target = field.PercentageOf;
        for (int j = 0; j < definition.GetFieldCount(); j++)
        {
            if (definition.GetField(j).FieldId == target)
            {
                return j;
            }
        }

        return null;
    }
}
