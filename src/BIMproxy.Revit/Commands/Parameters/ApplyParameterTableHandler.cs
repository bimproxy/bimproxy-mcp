// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Exports;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Parameters;

/// <summary>
/// <c>apply_parameter_table</c> (toolset parameters, Write): writes a table of parameter values (rows of uniqueId and values by
/// parameter name) in one transaction group, so one undo. Every value is resolved, validated and converted by the same code as
/// <c>set_parameters</c>; aliases in text values are restored; rows with an error are reported with their index.
/// </summary>
public sealed class ApplyParameterTableHandler : RevitWriteHandler<ApplyParameterTableRequest, ApplyParameterTableResult>
{
    private const double RealTolerance = 1e-6;

    private readonly ConditionalWeakTable<WriteContext<ApplyParameterTableRequest>, PreparedTable> _prepared = new();
    private readonly ElementParameterResolver _resolver;
    private readonly ParameterReader _reader;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="resolver">Element parameter resolver.</param>
    /// <param name="reader">Typed parameter value reader.</param>
    /// <param name="text">Model text factory.</param>
    public ApplyParameterTableHandler(
        ToolHandlerServices services,
        ElementParameterResolver resolver,
        ParameterReader reader,
        ModelTextFactory text)
        : base(services)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ApplyParameterTableTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ApplyParameterTableRequest> RequestTypeInfo => ContractsJsonContext.Default.ApplyParameterTableRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ApplyParameterTableResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultApplyParameterTableResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ApplyParameterTableRequest> context)
    {
        PreparedTable table = Prepare(context);
        return new WritePlan(
            CreateCount: 0,
            ModifyCount: table.AffectedElementCount,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(
                CultureInfo.InvariantCulture,
                "Write {0} parameter value(s) from {1} row(s) on {2} element(s); {3} row(s) with errors.",
                table.ValidRows.Sum(static r => r.Cells.Count(static c => c.Changes)),
                table.Rows.Count,
                table.AffectedElementCount,
                table.ErrorRowCount));
    }

    /// <inheritdoc />
    protected override ApplyParameterTableResult Apply(WriteContext<ApplyParameterTableRequest> context)
    {
        Document document = context.Document.Document;
        PreparedTable table = Prepare(context);

        var outcomes = new Dictionary<int, RowOutcome>();
        List<PreparedRow> work = table.ValidRows.Where(static r => r.Cells.Any(static c => c.Changes)).ToList();
        if (work.Count > 0)
        {
            context.RunInChunks(work, "BIMproxy: apply parameter table", chunk =>
            {
                foreach (PreparedRow row in chunk)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    outcomes[row.Index] = ApplyRow(context, document, row, table.AbortOnError);
                }
            });
        }

        _ = _prepared.Remove(context);
        return BuildResult(table, outcomes);
    }

    private static string? OnErrorOf(ApplyParameterTableRequest request) => request.OnError?.Trim().ToLowerInvariant();

    // Two numbers closer than 1e-6 in the export unit are the same value (the file carries the value as the AI read it).
    private static bool IsUnchanged(Document document, SetParametersHandler.ResolvedParameterAssignment op)
    {
        Parameter parameter = op.Slot.Parameter;
        if (op.Value.StorageKind == ParameterStorageKind.RealNumber && parameter.HasValue
            && SetParametersHandler.ResolveTableUnit(document, parameter) is { } unit)
        {
            double current = UnitUtils.ConvertFromInternalUnits(parameter.AsDouble(), unit);
            double wanted = UnitUtils.ConvertFromInternalUnits(op.Value.DoubleValue, unit);
            return Math.Abs(current - wanted) < RealTolerance;
        }

        return SetParametersHandler.IsAlreadyEqual(parameter, op.Value);
    }

    private static BimproxyException AbortFailure(PreparedRow row, string parameter, string code, string message, string? hint) =>
        new(
            code,
            message,
            hint ?? "Fix the row, or use onError 'skip' to apply the other rows.",
            ErrorDetails.Technical(
                ("row", row.Index.ToString(CultureInfo.InvariantCulture)),
                ("uniqueId", row.UniqueId),
                ("parameter", parameter)));

    private RowOutcome ApplyRow(WriteContext<ApplyParameterTableRequest> context, Document document, PreparedRow row, bool abortOnError)
    {
        var writes = new List<(SetParametersHandler.ResolvedParameterAssignment Op, SetParametersHandler.AssignmentWrite Write)>();
        List<PreparedCell> cellsToWrite = row.Cells.Where(c => c.Changes && !IsUnchanged(document, c.Op)).ToList();
        if (cellsToWrite.Count == 0)
        {
            return new RowOutcome(ParameterTableRowStatus.Unchanged, [], null);
        }

        // A row is atomic: its values are written in a sub-transaction and nothing is recorded until the row is kept.
        using var sub = new SubTransaction(document);
        if (sub.Start() != TransactionStatus.Started)
        {
            throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not start the transaction of a row.", "Check that the document is not read-only or being edited, then retry once.");
        }

        foreach (PreparedCell cell in cellsToWrite)
        {
            try
            {
                if (SetParametersHandler.WriteAssignment(context, document, _reader, _text, cell.Op) is { } write)
                {
                    writes.Add((cell.Op, write));
                }
            }
            catch (BimproxyException ex)
            {
                RollBack(sub);
                if (abortOnError)
                {
                    throw AbortFailure(row, cell.Name, ex.Code, ex.Message, ex.Hint);
                }

                return new RowOutcome(ParameterTableRowStatus.Failed, [], new RowError(row.Index, row.UniqueId, cell.Name, ex.Code, ex.Message));
            }
        }

        if (sub.Commit() != TransactionStatus.Committed)
        {
            RollBack(sub);
            const string message = "Revit did not keep the values of this row.";
            if (abortOnError)
            {
                throw AbortFailure(row, string.Empty, ErrorCodes.RevitFailure, message, null);
            }

            return new RowOutcome(ParameterTableRowStatus.Failed, [], new RowError(row.Index, row.UniqueId, null, ErrorCodes.RevitFailure, message));
        }

        var cells = new List<ParameterTableCell>(writes.Count);
        foreach ((SetParametersHandler.ResolvedParameterAssignment op, SetParametersHandler.AssignmentWrite write) in writes)
        {
            SetParametersHandler.RecordAssignment(context, op, write);
            cells.Add(new ParameterTableCell(op.Slot.CanonicalId, write.Before, write.After));
        }

        return new RowOutcome(cells.Count > 0 ? ParameterTableRowStatus.Changed : ParameterTableRowStatus.Unchanged, cells, null);
    }

    private static void RollBack(SubTransaction sub)
    {
        if (sub.HasStarted())
        {
            _ = sub.RollBack();
        }
    }

    private ApplyParameterTableResult BuildResult(PreparedTable table, Dictionary<int, RowOutcome> outcomes)
    {
        var results = new List<ParameterTableRowResult>(table.Rows.Count);
        var errors = new List<RowError>();
        int changedRows = 0;
        int unchangedRows = 0;
        int errorRows = 0;
        int changedValues = 0;

        foreach (PreparedRow row in table.Rows)
        {
            if (row.Error is { } prepared)
            {
                errors.Add(prepared);
                errorRows++;
                results.Add(new ParameterTableRowResult(row.Index, row.UniqueId, row.ElementId, ParameterTableRowStatus.Error, []));
                continue;
            }

            RowOutcome outcome = outcomes.TryGetValue(row.Index, out RowOutcome? done)
                ? done
                : new RowOutcome(ParameterTableRowStatus.Unchanged, [], null);
            if (outcome.Error is { } writeError)
            {
                errors.Add(writeError);
                errorRows++;
            }

            if (outcome.Status == ParameterTableRowStatus.Unchanged)
            {
                unchangedRows++;
            }
            else if (outcome.Status == ParameterTableRowStatus.Changed)
            {
                changedRows++;
            }

            changedValues += outcome.Cells.Count;
            results.Add(new ParameterTableRowResult(row.Index, row.UniqueId, row.ElementId, outcome.Status, outcome.Cells));
        }

        // Rows that changed or failed come first when the list is capped; the list itself stays in row order.
        bool rowsTruncated = results.Count > ApplyParameterTableTool.MaxListedRows;
        List<ParameterTableRowResult> listed = rowsTruncated
            ? results
                .OrderBy(static r => r.Status == ParameterTableRowStatus.Unchanged ? 1 : 0)
                .ThenBy(static r => r.Row)
                .Take(ApplyParameterTableTool.MaxListedRows)
                .OrderBy(static r => r.Row)
                .ToList()
            : results;

        errors.Sort(static (a, b) => a.Row.CompareTo(b.Row));
        List<ParameterTableRowError> listedErrors = errors
            .Take(ApplyParameterTableTool.MaxListedErrors)
            .Select(e => new ParameterTableRowError(e.Row, e.UniqueId, e.Parameter is null ? null : _text.Create(e.Parameter, DataClass.Technical), e.Code, _text.Create(EgressFilter.MaskLocalPaths(e.Message), DataClass.FreeText)))
            .ToList();

        return new ApplyParameterTableResult(
            table.Rows.Count,
            changedRows,
            unchangedRows,
            errorRows,
            changedValues,
            table.AffectedElementCount,
            listed,
            rowsTruncated,
            listedErrors,
            errors.Count > ApplyParameterTableTool.MaxListedErrors);
    }

    // Plan and Apply of one call share the same context: the table is resolved once.
    private PreparedTable Prepare(WriteContext<ApplyParameterTableRequest> context)
    {
        if (_prepared.TryGetValue(context, out PreparedTable? cached))
        {
            return cached;
        }

        PreparedTable table = PrepareCore(context);
        _prepared.Add(context, table);
        return table;
    }

    private PreparedTable PrepareCore(WriteContext<ApplyParameterTableRequest> context)
    {
        Document document = context.Document.Document;
        ApplyParameterTableRequest request = context.Request;

        if (request.Rows is null || request.Rows.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'rows' must contain at least 1 row.",
                "Pass 1 to " + ApplyParameterTableTool.MaxRows.ToString(CultureInfo.InvariantCulture) + " rows of { uniqueId, values }.");
        }

        if (request.Rows.Count > ApplyParameterTableTool.MaxRows)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'rows' accepts at most {0} rows per call.", ApplyParameterTableTool.MaxRows),
                "Split the table into calls of at most " + ApplyParameterTableTool.MaxRows.ToString(CultureInfo.InvariantCulture) + " rows.",
                ErrorDetails.Technical(
                    ("count", request.Rows.Count.ToString(CultureInfo.InvariantCulture)),
                    ("max", ApplyParameterTableTool.MaxRows.ToString(CultureInfo.InvariantCulture))));
        }

        string? onError = OnErrorOf(request);
        if (onError is not null && onError != "skip" && onError != "abort")
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'onError' must be 'skip' or 'abort'.", "Use 'skip' (default) or 'abort'.");
        }

        bool abort = onError == "abort";
        var rows = new List<PreparedRow>(request.Rows.Count);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < request.Rows.Count; index++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            rows.Add(PrepareRow(context, document, request.Rows[index], index, seen));
        }

        // Rows may reach the same target (a type parameter is shared by every instance of the type): the first row that asks a new
        // value owns it, a later row that asks another value fails and names the first.
        var conflicts = new ParameterCellConflicts();
        var tally = new SetParametersHandler.AffectedElementTally(document);
        for (int i = 0; i < rows.Count; i++)
        {
            PreparedRow row = rows[i];
            if (row.Error is not null)
            {
                continue;
            }

            List<PreparedCell> changing = row.Cells.Where(static c => c.Changes).ToList();
            PreparedRow? failed = null;
            foreach (PreparedCell cell in changing)
            {
                if (conflicts.Find(RevitElements.ToInt64(cell.Op.TargetElement.Id), cell.Op.Slot.CanonicalId, row.Index, cell.Op.Value) is { } first)
                {
                    failed = row with
                    {
                        Cells = [],
                        Error = new RowError(
                            row.Index,
                            row.UniqueId,
                            cell.Name,
                            ErrorCodes.InvalidArguments,
                            "Row " + first.ToString(CultureInfo.InvariantCulture) + " already sets a different value for this same parameter of the same target (an element type is shared by several rows): give it once."),
                    };
                    break;
                }
            }

            if (failed is not null)
            {
                rows[i] = failed;
                continue;
            }

            foreach (PreparedCell cell in changing)
            {
                _ = conflicts.Register(RevitElements.ToInt64(cell.Op.TargetElement.Id), cell.Op.Slot.CanonicalId, row.Index, cell.Op.Value);
                tally.Add(cell.Op);
            }
        }

        List<PreparedRow> errorRows = rows.Where(static r => r.Error is not null).ToList();
        if (abort && errorRows.Count > 0)
        {
            var details = new List<(string Key, string Value)>
            {
                ("errorRows", errorRows.Count.ToString(CultureInfo.InvariantCulture)),
            };
            foreach (PreparedRow bad in errorRows.Take(5))
            {
                string at = bad.Index.ToString(CultureInfo.InvariantCulture);
                details.Add(("row" + at, bad.Error!.Message));
                details.Add(("row" + at + "UniqueId", bad.UniqueId));
                if (bad.Error.Parameter is not null)
                {
                    details.Add(("row" + at + "Parameter", bad.Error.Parameter));
                }
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                errorRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) have errors and 'onError' is 'abort': nothing was written.",
                "Fix the rows listed in the details (zero-based row index), or use onError 'skip' to apply the valid rows and get the full error list.",
                ErrorDetails.Technical(details.ToArray()));
        }

        return new PreparedTable(rows, tally.AffectedElementCount, abort);
    }

    private PreparedRow PrepareRow(
        WriteContext<ApplyParameterTableRequest> context,
        Document document,
        ParameterTableRow? source,
        int index,
        Dictionary<string, int> seen)
    {
        string uniqueId = source?.UniqueId?.Trim() ?? string.Empty;
        PreparedRow Fail(string code, string message, string? parameter = null, long? elementId = null) =>
            new(index, uniqueId, elementId, [], new RowError(index, uniqueId, parameter, code, message));

        if (source is null || uniqueId.Length == 0)
        {
            return Fail(ErrorCodes.InvalidArguments, "Every row needs a non-empty 'uniqueId'.");
        }

        if (seen.TryGetValue(uniqueId, out int first))
        {
            return Fail(
                ErrorCodes.InvalidArguments,
                "This uniqueId already appears in row " + first.ToString(CultureInfo.InvariantCulture) + ": merge the values into one row.");
        }

        seen[uniqueId] = index;

        if (source.Values is null || source.Values.Count == 0 || source.Values.Count > ApplyParameterTableTool.MaxValuesPerRow)
        {
            return Fail(
                ErrorCodes.InvalidArguments,
                "'values' needs 1 to " + ApplyParameterTableTool.MaxValuesPerRow.ToString(CultureInfo.InvariantCulture) + " parameters.");
        }

        Element? element = document.GetElement(uniqueId);
        if (element is null)
        {
            return Fail(ErrorCodes.InvalidArguments, "No element with this uniqueId exists in the target document.");
        }

        long elementId = RevitElements.ToInt64(element.Id);

        // The parameters of the element are collected once for every name of the row.
        ParameterScope scope = _resolver.CreateScope(element, SetParametersHandler.AssociatedTypeOf(document, element));
        var cells = new List<PreparedCell>(source.Values.Count);
        var targets = new HashSet<(long Element, string Parameter)>();
        int position = 0;
        foreach (KeyValuePair<string, JsonElement> pair in source.Values)
        {
            string name = pair.Key?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                return Fail(ErrorCodes.InvalidArguments, "A parameter name is empty.", null, elementId);
            }

            try
            {
                JsonElement value = RehydrateValue(pair.Value, context.Egress);
                var entry = new ParameterChangeInput { Id = elementId, Parameter = name, Value = value };
                SetParametersHandler.ResolvedParameterAssignment operation =
                    SetParametersHandler.ResolveEntry(_resolver, document, entry, position, scope, ignoreReadOnly: true);
                if (!targets.Add((RevitElements.ToInt64(operation.TargetElement.Id), operation.Slot.CanonicalId)))
                {
                    return Fail(ErrorCodes.InvalidArguments, "Two names in this row are the same parameter: give each parameter once.", name, elementId);
                }

                bool unchanged = IsUnchanged(document, operation);
                if (operation.Slot.Parameter.IsReadOnly)
                {
                    // A read-only column is exported to be read: kept as it is, it is ignored; a changed value is refused.
                    if (!unchanged)
                    {
                        return Fail(ErrorCodes.InvalidArguments, "Parameter '" + operation.Slot.CanonicalId + "' is read-only and the value differs from the model: it cannot be changed.", name, elementId);
                    }

                    position++;
                    continue;
                }

                cells.Add(new PreparedCell(operation, name, !unchanged));
            }
            catch (BimproxyException ex)
            {
                return Fail(ex.Code, ex.Message, name, elementId);
            }

            position++;
        }

        return new PreparedRow(index, uniqueId, elementId, cells, null);
    }

    // Aliases in a text value are restored like in every write; a mask placeholder is not a value and is never written.
    private static JsonElement RehydrateValue(JsonElement value, EgressFilter egress)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return value;
        }

        // The exports protect spreadsheets with an apostrophe before '=', '+', '-', '@', tab or carriage return: it is not part of the value.
        string text = CsvWriter.RemoveFormulaGuard(value.GetString() ?? string.Empty);
        if (text.Contains(Aliases.MaskPrefix, StringComparison.Ordinal))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The value is a masked placeholder ('" + Aliases.MaskPrefix + "...'), not a real value: it was hidden by the privacy level and cannot be written back.",
                "Leave the cell out of the table, or ask the user for the real value.");
        }

        string restored = AliasRehydrator.RehydrateText(text, egress);
        if (string.Equals(restored, value.GetString(), StringComparison.Ordinal))
        {
            return value;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(restored);
        }

        using JsonDocument document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private sealed record RowError(int Row, string UniqueId, string? Parameter, string Code, string Message);

    private sealed record PreparedCell(SetParametersHandler.ResolvedParameterAssignment Op, string Name, bool Changes);

    private sealed record PreparedRow(
        int Index,
        string UniqueId,
        long? ElementId,
        List<PreparedCell> Cells,
        RowError? Error);

    private sealed record RowOutcome(string Status, List<ParameterTableCell> Cells, RowError? Error);

    private sealed class PreparedTable
    {
        public PreparedTable(List<PreparedRow> rows, int affectedElementCount, bool abortOnError)
        {
            Rows = rows;
            AffectedElementCount = affectedElementCount;
            AbortOnError = abortOnError;
            ValidRows = rows.Where(static r => r.Error is null).ToList();
        }

        public List<PreparedRow> Rows { get; }

        public List<PreparedRow> ValidRows { get; }

        public int AffectedElementCount { get; }

        public bool AbortOnError { get; }

        public int ErrorRowCount => Rows.Count - ValidRows.Count;
    }
}
