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
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>Handler for <c>manage_units</c> (toolset documents, Write)</summary>
public sealed class ManageUnitsHandler : RevitWriteHandler<ManageUnitsRequest, ManageUnitsResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageUnitsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManageUnitsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageUnitsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageUnitsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageUnitsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageUnitsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageUnitsRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        if (prepared.Operation == UnitOperations.List)
        {
            return new WritePlan(0, 0, 0, DeletedElementKinds.None, "List the project units.");
        }

        return new WritePlan(
            0,
            prepared.Changed.Count > 0 ? 1 : 0,
            0,
            DeletedElementKinds.None,
            prepared.Changed.Count > 0 ? "Change the unit format of the project." : "The unit format already has these values.");
    }

    /// <inheritdoc />
    protected override ManageUnitsResult Apply(WriteContext<ManageUnitsRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        Units units = document.GetUnits();
        if (prepared.Operation == UnitOperations.List)
        {
            List<ForgeTypeId> listed = prepared.Spec is { } one ? new List<ForgeTypeId> { one } : UnitSettingsSupport.ModifiableSpecs();
            return Result(units, prepared, listed, detail: prepared.Spec is not null);
        }

        if (prepared.Changed.Count > 0)
        {
            ForgeTypeId spec = prepared.Spec!;
            ProjectInfo info = document.ProjectInformation
                ?? throw new BimproxyException(ErrorCodes.WrongDocumentKind, "The document has no project information.", "Use a project document.");
            context.EnsureEditable(info);
            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(info.Id),
                info.UniqueId,
                UndoOperationKind.RestoreUnits,
                ParameterKey: spec.TypeId,
                StringValue: prepared.Before!.Encode()));
            context.Transaction("BIMproxy: change project units", () =>
            {
                units.SetFormatOptions(spec, prepared.Options!);
                document.SetUnits(units);
            });
            string field = "units." + UnitKeys.KeyOf(spec.TypeId);
            context.RecordChange(info.Id, field, Text(Describe(prepared.Before!)), Text(Describe(prepared.After!)));
            context.RecordModified(info);
        }

        return Result(document.GetUnits(), prepared, [prepared.Spec!], detail: true);
    }

    private static string Describe(UnitFormatState state) =>
        UnitKeys.KeyOf(state.UnitTypeId) + "/" + UnitKeys.KeyOf(state.SymbolTypeId) + "/" + state.Accuracy.ToString("R", CultureInfo.InvariantCulture);

    private ParameterData Text(string value) => ParameterData.FromText(_text.Create(value, DataClass.Technical));

    private static ManageUnitsResult Result(Units units, Prepared prepared, IReadOnlyList<ForgeTypeId> listed, bool detail) =>
        new(
            prepared.Operation,
            [.. listed.Select(spec => Format(units, spec, detail))],
            units.DecimalSymbol == DecimalSymbol.Comma ? "comma" : "dot",
            units.DigitGroupingSymbol.ToString().ToLowerInvariant(),
            prepared.Changed);

    private static UnitSpecFormat Format(Units units, ForgeTypeId spec, bool detail)
    {
        FormatOptions options = units.GetFormatOptions(spec);
        UnitFormatState state = UnitSettingsSupport.Read(options);
        string label;
        try
        {
            label = LabelUtils.GetLabelForSpec(spec);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            label = UnitKeys.KeyOf(spec.TypeId);
        }

        IReadOnlyList<string>? validUnits = null;
        IReadOnlyList<string>? validSymbols = null;
        if (detail)
        {
            validUnits = [.. UnitUtils.GetValidUnits(spec).Select(u => UnitKeys.KeyOf(u.TypeId))];
            validSymbols = [UnitKeys.NoSymbol, .. options.GetValidSymbols().Select(s => UnitKeys.KeyOf(s.TypeId)).Where(k => k != UnitKeys.NoSymbol)];
        }

        return new UnitSpecFormat(
            UnitKeys.KeyOf(spec.TypeId),
            label,
            UnitKeys.KeyOf(state.UnitTypeId),
            UnitKeys.KeyOf(state.SymbolTypeId),
            state.Accuracy,
            state.SuppressTrailingZeros,
            state.SuppressLeadingZeros,
            state.UsePlusPrefix,
            state.UseDigitGrouping,
            state.SuppressSpaces,
            validUnits,
            validSymbols);
    }

    private static Prepared Prepare(Document document, ManageUnitsRequest request)
    {
        string operation = request.Operation ?? UnitOperations.List;
        Units units = document.GetUnits();
        ForgeTypeId? spec = null;
        if (!string.IsNullOrWhiteSpace(request.Spec))
        {
            spec = UnitSettingsSupport.FindSpec(request.Spec!)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Unknown quantity '" + request.Spec + "'.",
                    "Use a 'spec' from the list.",
                    ErrorDetails.Technical(("validValues", string.Join(", ", UnitSettingsSupport.ModifiableSpecs().Select(s => UnitKeys.KeyOf(s.TypeId))))));
        }

        if (operation == UnitOperations.List)
        {
            return new Prepared(operation, spec, null, null, null, []);
        }

        if (operation != UnitOperations.Set)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'list' or 'set'.");
        }

        if (spec is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'spec' is required to set a unit format.", "Pass the quantity to change, e.g. 'length' (see the list).");
        }

        FormatOptions options = units.GetFormatOptions(spec);
        UnitFormatState before = UnitSettingsSupport.Read(options);
        if (request.Unit is null && request.Symbol is null && request.Accuracy is null && request.SuppressTrailingZeros is null
            && request.SuppressLeadingZeros is null && request.UsePlusPrefix is null && request.UseDigitGrouping is null && request.SuppressSpaces is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Nothing to change.", "Pass at least one of: unit, symbol, accuracy, suppressTrailingZeros, suppressLeadingZeros, usePlusPrefix, useDigitGrouping, suppressSpaces.");
        }

        if (request.Unit is not null)
        {
            ForgeTypeId unit = UnitUtils.GetValidUnits(spec).FirstOrDefault(u => UnitKeys.Matches(request.Unit, u.TypeId))
                ?? throw Invalid(
                    "The unit '" + request.Unit + "' does not suit this quantity.",
                    "Use one of 'validUnits' (list with 'spec').",
                    UnitUtils.GetValidUnits(spec).Select(u => UnitKeys.KeyOf(u.TypeId)));
            options.SetUnitTypeId(unit);
            if (request.Symbol is null && UnitKeys.KeyOf(before.SymbolTypeId) != UnitKeys.NoSymbol && !options.IsValidSymbol(new ForgeTypeId(before.SymbolTypeId)))
            {
                options.SetSymbolTypeId(new ForgeTypeId());
            }
        }

        if (request.Symbol is not null)
        {
            ForgeTypeId symbol = UnitKeys.Matches(request.Symbol, null)
                ? new ForgeTypeId()
                : options.GetValidSymbols().FirstOrDefault(s => UnitKeys.Matches(request.Symbol, s.TypeId))
                    ?? throw Invalid(
                        "The symbol '" + request.Symbol + "' does not suit this unit.",
                        "Use one of 'validSymbols' (list with 'spec'), or 'none'.",
                        options.GetValidSymbols().Select(s => UnitKeys.KeyOf(s.TypeId)));
            options.SetSymbolTypeId(symbol);
        }

        if (request.Accuracy is { } accuracy)
        {
            if (!options.IsValidAccuracy(accuracy))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This rounding is not valid for the unit.",
                    "Use a power of ten such as 1, 0.1 or 0.01 in the display unit (some units, such as fractions of inches, take 1/2, 1/4, 1/8...).");
            }

            options.Accuracy = accuracy;
        }

        RequireOption("suppressTrailingZeros", request.SuppressTrailingZeros, options.CanSuppressTrailingZeros());
        RequireOption("suppressLeadingZeros", request.SuppressLeadingZeros, options.CanSuppressLeadingZeros());
        RequireOption("usePlusPrefix", request.UsePlusPrefix, options.CanUsePlusPrefix());
        RequireOption("suppressSpaces", request.SuppressSpaces, options.CanSuppressSpaces());
        options.SuppressTrailingZeros = request.SuppressTrailingZeros ?? options.SuppressTrailingZeros;
        options.SuppressLeadingZeros = request.SuppressLeadingZeros ?? options.SuppressLeadingZeros;
        options.UsePlusPrefix = request.UsePlusPrefix ?? options.UsePlusPrefix;
        options.UseDigitGrouping = request.UseDigitGrouping ?? options.UseDigitGrouping;
        options.SuppressSpaces = request.SuppressSpaces ?? options.SuppressSpaces;

        UnitFormatState after = UnitSettingsSupport.Read(options);
        var changed = new List<string>();
        AddIf(changed, "unit", before.UnitTypeId != after.UnitTypeId);
        AddIf(changed, "symbol", before.SymbolTypeId != after.SymbolTypeId);
        AddIf(changed, "accuracy", before.Accuracy != after.Accuracy);
        AddIf(changed, "suppressTrailingZeros", before.SuppressTrailingZeros != after.SuppressTrailingZeros);
        AddIf(changed, "suppressLeadingZeros", before.SuppressLeadingZeros != after.SuppressLeadingZeros);
        AddIf(changed, "usePlusPrefix", before.UsePlusPrefix != after.UsePlusPrefix);
        AddIf(changed, "useDigitGrouping", before.UseDigitGrouping != after.UseDigitGrouping);
        AddIf(changed, "suppressSpaces", before.SuppressSpaces != after.SuppressSpaces);
        return new Prepared(operation, spec, options, before, after, changed);
    }

    private static void AddIf(List<string> list, string name, bool changed)
    {
        if (changed)
        {
            list.Add(name);
        }
    }

    private static void RequireOption(string name, bool? requested, bool available)
    {
        if (requested == true && !available)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + name + "' is not available for this unit.", "Leave it out, or pick another unit first.");
        }
    }

    private static BimproxyException Invalid(string message, string hint, IEnumerable<string> valid) =>
        new(ErrorCodes.InvalidArguments, message, hint, ErrorDetails.Technical(("validValues", string.Join(", ", valid.Distinct()))));

    private sealed record Prepared(string Operation, ForgeTypeId? Spec, FormatOptions? Options, UnitFormatState? Before, UnitFormatState? After, List<string> Changed);
}
