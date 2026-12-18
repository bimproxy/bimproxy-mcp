// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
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
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Schedules;

/// <summary>Handler for <c>find_schedule_elements</c> (schedules, Read)</summary>
public sealed class FindScheduleElementsHandler : RevitToolHandler<FindScheduleElementsRequest, FindScheduleElementsResult>
{
    private const int MaxColumns = 12;
    private const int CancellationStep = 200;

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly ParameterCatalog _parameters;

    /// <summary>Initializes a new instance.</summary>
    public FindScheduleElementsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, ParameterCatalog parameters)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
        _parameters = parameters;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ScheduleDefinitionTools.FindElements;

    /// <inheritdoc />
    protected override JsonTypeInfo<FindScheduleElementsRequest> RequestTypeInfo => ContractsJsonContext.Default.FindScheduleElementsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<FindScheduleElementsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseFindScheduleElementsResult;

    /// <inheritdoc />
    protected override FindScheduleElementsResult Execute(ToolCall<FindScheduleElementsRequest> toolCall)
    {
        // Aliases written by the AI in the search texts stand for real values of this project.
        FindScheduleElementsRequest request = AliasRehydrator.Rehydrate(toolCall.Request, RequestTypeInfo, toolCall.Egress);
        PageWindow window = _paginator.GetWindow(request);
        Document document = toolCall.Document.Document;
        ViewSchedule schedule = ScheduleDefinitionSupport.GetSchedule(document, request.ScheduleId);

        string? rowText = string.IsNullOrWhiteSpace(request.RowText) ? null : request.RowText!.Trim();
        EgressFilter egress = toolCall.Egress;
        if (rowText is not null)
        {
            // Cells are free text: masked at Strict, so a part search on them is an oracle (ADR 0016).
            TextOracleGuard.Ensure(TextComparison.Substring, egress.Level, valuesAliased: false);

            // At Protected the search runs on the cells as the AI sees them (aliases), never on hidden text.
            rowText = TextOracleGuard.VisibleText(egress, rowText);
        }
        if ((request.Field is null) != (request.Value is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'field' and 'value' go together.", "Pass both, or neither.");
        }

        ScheduleDefinition definition = schedule.Definition;
        ScheduleField? matched = null;
        if (request.Field is not null)
        {
            (matched, _) = ScheduleDefinitionSupport.FindField(definition, _parameters, request.Field, null);
        }

        // Each field is resolved to the way its parameter is read once, not again for every element and column.
        List<ScheduleField> columns = Enumerable.Range(0, definition.GetFieldCount())
            .Select(definition.GetField)
            .Where(f => !f.IsHidden)
            .Take(MaxColumns)
            .ToList();
        List<FieldReader> readers = columns.Select(f => FieldReader.Create(document, f)).ToList();
        FieldReader? matchedReader = matched is null ? null : FieldReader.Create(document, matched);

        var types = new Dictionary<ElementId, Element?>();

        List<ElementId> ids = Collect(document, schedule);
        ids.Sort((a, b) => RevitElements.ToInt64(a).CompareTo(RevitElements.ToInt64(b)));

        // Filter first, reading only the values the filters need; the columns are read for the returned page only.
        List<ElementId> selected = ids;
        if (matched is not null || rowText is not null)
        {
            selected = new List<ElementId>();
            string? wanted = request.Value?.Trim();
            int visited = 0;
            foreach (ElementId id in ids)
            {
                if (visited++ % CancellationStep == 0)
                {
                    toolCall.CancellationToken.ThrowIfCancellationRequested();
                }

                if (document.GetElement(id) is not { } element)
                {
                    continue;
                }

                string? matchedValue = matched is null ? null : matchedReader!.Read(document, element, types);
                if (matchedValue is not null && !string.Equals(matchedValue, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (rowText is not null
                    && !(matchedValue is not null && ScheduleDefinitionSupport.ContainsText(TextOracleGuard.VisibleText(egress, matchedValue), rowText))
                    && !readers.Any(f => ScheduleDefinitionSupport.ContainsText(TextOracleGuard.VisibleText(egress, f.Read(document, element, types)), rowText)))
                {
                    continue;
                }

                selected.Add(id);
            }
        }

        Page<ScheduleElementRow> page = Paginator.Paginate(
            selected,
            window,
            id =>
            {
                toolCall.CancellationToken.ThrowIfCancellationRequested();
                Element element = document.GetElement(id);
                return new ScheduleElementRow(
                    RevitElements.ToRef(element),
                    readers.Select(f => _text.Create(f.Read(document, element, types), DataClass.FreeText)).ToList());
            });
        return new FindScheduleElementsResult(
            RevitElements.ToRef(schedule),
            _text.Create(schedule.Name, DataClass.Technical),
            columns.Select(f => _text.Create(f.ColumnHeading, DataClass.Technical)).ToList(),
            page.Items,
            page.TotalCount,
            page.NextCursor);
    }

    private static List<ElementId> Collect(Document document, ViewSchedule schedule)
    {
        // The elements of a schedule are computed on demand, inside a transaction that is always rolled back.
        if (document.IsModifiable || document.IsReadOnly)
        {
            return CollectElements(document, schedule);
        }

        using var transaction = new Transaction(document, "BIMproxy: read schedule elements");
        _ = transaction.Start();

        // Same failure handling as the writes: no dialog, a failure rolls the transaction back.
        new BimproxyFailureHandler().AttachTo(transaction);
        try
        {
            _ = schedule.RefreshData();
            document.Regenerate();
            return CollectElements(document, schedule);
        }
        finally
        {
            // The transaction can already be rolled back by Revit after a failure.
            if (transaction.GetStatus() == TransactionStatus.Started)
            {
                _ = transaction.RollBack();
            }
        }
    }

    private static List<ElementId> CollectElements(Document document, ViewSchedule schedule)
    {
        try
        {
            using var collector = new FilteredElementCollector(document, schedule.Id);
            return collector.ToElementIds().ToList();
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit cannot list the elements of this schedule (for example a key schedule, or a schedule of a category without elements).",
                "Use get_schedule_data for the rows, or query_elements for the category.",
                ex);
        }
    }

    private static string ValueText(Parameter parameter) => parameter.StorageType switch
    {
        StorageType.Integer => parameter.AsInteger().ToString(CultureInfo.InvariantCulture),
        StorageType.Double => parameter.AsDouble().ToString("0.######", CultureInfo.InvariantCulture),
        _ => string.Empty,
    };

    private static Element? TypeOf(Document document, Element element, Dictionary<ElementId, Element?> cache)
    {
        if (element.GetTypeId() is not { } id || id == ElementId.InvalidElementId)
        {
            return null;
        }

        if (!cache.TryGetValue(id, out Element? type))
        {
            type = document.GetElement(id);
            cache.Add(id, type);
        }

        return type;
    }

    /// <summary>How the parameter behind one schedule field is looked up, decided once per field.</summary>
    private sealed class FieldReader
    {
        private readonly bool _readable;
        private readonly bool _instanceFirst;
        private readonly BuiltInParameter? _builtIn;
        private readonly Guid? _guid;
        private readonly string? _name;

        private FieldReader(bool readable, bool instanceFirst, BuiltInParameter? builtIn, Guid? guid, string? name)
        {
            _readable = readable;
            _instanceFirst = instanceFirst;
            _builtIn = builtIn;
            _guid = guid;
            _name = name;
        }

        public static FieldReader Create(Document document, ScheduleField field)
        {
            if (field.FieldType is not (ScheduleFieldType.Instance or ScheduleFieldType.ElementType))
            {
                return new FieldReader(false, false, null, null, null);
            }

            bool instanceFirst = field.FieldType == ScheduleFieldType.Instance;
            long id = ScheduleDefinitionSupport.ParameterIdValue(field.ParameterId);
            if (id < -1)
            {
                BuiltInParameter builtIn = (BuiltInParameter)id;
                return Enum.IsDefined(typeof(BuiltInParameter), (BuiltInParameter)id)
                    ? new FieldReader(true, instanceFirst, builtIn, null, null)
                    : new FieldReader(false, instanceFirst, null, null, null);
            }

            if (id > 0 && document.GetElement(field.ParameterId) is ParameterElement parameterElement)
            {
                return parameterElement is SharedParameterElement shared
                    ? new FieldReader(true, instanceFirst, null, shared.GuidValue, null)
                    : new FieldReader(true, instanceFirst, null, null, parameterElement.Name);
            }

            return new FieldReader(false, instanceFirst, null, null, null);
        }

        public string Read(Document document, Element element, Dictionary<ElementId, Element?> types)
        {
            if (!_readable)
            {
                return string.Empty;
            }

            Element? type = TypeOf(document, element, types);
            Parameter? parameter = Find(_instanceFirst ? element : type) ?? Find(type) ?? Find(element);
            if (parameter is null || !parameter.HasValue)
            {
                return string.Empty;
            }

            return parameter.AsValueString() ?? parameter.AsString() ?? ValueText(parameter);
        }

        private Parameter? Find(Element? owner)
        {
            if (owner is null)
            {
                return null;
            }

            if (_builtIn is { } builtIn)
            {
                return owner.get_Parameter(builtIn);
            }

            return _guid is { } guid ? owner.get_Parameter(guid) : owner.LookupParameter(_name!);
        }
    }
}
