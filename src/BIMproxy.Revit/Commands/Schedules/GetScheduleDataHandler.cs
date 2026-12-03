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
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Schedules;

/// <summary>Handler for <c>get_schedule_data</c> (schedules, Read): headings and rows of a schedule as displayed.</summary>
public sealed class GetScheduleDataHandler : RevitToolHandler<GetScheduleDataRequest, ScheduleDataResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public GetScheduleDataHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ScheduleTools.GetScheduleData;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetScheduleDataRequest> RequestTypeInfo => ContractsJsonContext.Default.GetScheduleDataRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ScheduleDataResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseScheduleDataResult;

    /// <inheritdoc />
    protected override ScheduleDataResult Execute(ToolCall<GetScheduleDataRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        if (toolCall.Request.ScheduleId <= 0
            || document.GetElement(new ElementId(toolCall.Request.ScheduleId)) is not ViewSchedule schedule
            || schedule.IsTemplate)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'scheduleId' does not correspond to a schedule in this document.",
                "Call list_views and use a view of viewType 'Schedule'.");
        }

        // The body of a closed schedule is only computed on demand, inside a transaction (ViewSchedule.RefreshData: since
        // Revit 2014). Read it in a transaction that is always rolled back: the document is never changed.
        if (document.IsModifiable || document.IsReadOnly)
        {
            return Read(schedule, window);
        }

        using var transaction = new Transaction(document, "BIMproxy: read schedule");
        _ = transaction.Start();
        try
        {
            _ = schedule.RefreshData();
            document.Regenerate();
            return Read(schedule, window);
        }
        finally
        {
            _ = transaction.RollBack();
        }
    }

    private ScheduleDataResult Read(ViewSchedule schedule, PageWindow window)
    {
        // ViewSchedule.GetTableData / TableData.GetSectionData / TableView.GetCellText (formatted text, as displayed): since Revit 2014.
        TableSectionData body = schedule.GetTableData().GetSectionData(SectionType.Body);
        int columnCount = body.NumberOfColumns;
        int firstColumn = body.FirstColumnNumber;
        var rows = new List<string[]>(Math.Max(0, body.NumberOfRows));
        for (int r = body.FirstRowNumber; r <= body.LastRowNumber; r++)
        {
            var cells = new string[columnCount];
            for (int c = 0; c < columnCount; c++)
            {
                cells[c] = schedule.GetCellText(SectionType.Body, r, firstColumn + c) ?? string.Empty;
            }

            rows.Add(cells);
        }

        ScheduleDefinition definition = schedule.Definition;
        List<string> headings = Enumerable.Range(0, definition.GetFieldCount())
            .Select(definition.GetField)
            .Where(f => !f.IsHidden)
            .Select(f => f.ColumnHeading)
            .ToList();

        // With headers shown, the body starts with the heading row (and sometimes an empty row): skip them.
        int skip = 0;
        if (definition.ShowHeaders && rows.Count > 0 && headings.Count == columnCount && rows[0].SequenceEqual(headings, StringComparer.Ordinal))
        {
            skip = 1;
            while (skip < rows.Count && rows[skip].All(string.IsNullOrWhiteSpace))
            {
                skip++;
            }
        }

        List<string[]> dataRows = rows.Skip(skip).ToList();
        IReadOnlyList<string> columns = headings.Count == columnCount ? headings : rows.FirstOrDefault() ?? [];
        Page<ScheduleRow> page = Paginator.Paginate(
            dataRows,
            window,
            cells => new ScheduleRow(cells.Select(t => _text.Create(t, DataClass.FreeText)).ToList()));

        return new ScheduleDataResult(
            RevitElements.ToRef(schedule),
            _text.Create(schedule.Name, DataClass.Technical),
            columns.Select(h => _text.Create(h, DataClass.Technical)).ToList(),
            page.Items,
            page.TotalCount,
            page.NextCursor);
    }
}
