// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>Reads and writes the format of the measurable quantities of the project units. Main thread only.</summary>
internal static class UnitSettingsSupport
{
    /// <summary>Gets the quantities whose format can be changed, in a stable order.</summary>
    public static List<ForgeTypeId> ModifiableSpecs() =>
        [.. Units.GetModifiableSpecs().OrderBy(s => UnitKeys.KeyOf(s.TypeId), StringComparer.OrdinalIgnoreCase)];

    /// <summary>Finds a quantity by its short key or its full type id; null when unknown or ambiguous.</summary>
    public static ForgeTypeId? FindSpec(string key)
    {
        List<ForgeTypeId> specs = ModifiableSpecs();
        ForgeTypeId? exact = specs.FirstOrDefault(s => string.Equals(s.TypeId, key.Trim(), StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        List<ForgeTypeId> matches = [.. specs.Where(s => UnitKeys.Matches(key, s.TypeId))];
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>Reads a format as the state kept for undo.</summary>
    public static UnitFormatState Read(FormatOptions options) =>
        new(
            options.GetUnitTypeId().TypeId,
            options.GetSymbolTypeId().TypeId,
            options.Accuracy,
            options.SuppressTrailingZeros,
            options.SuppressLeadingZeros,
            options.UsePlusPrefix,
            options.UseDigitGrouping,
            options.SuppressSpaces);

    /// <summary>Puts a state into a format; every field is applied.</summary>
    public static void Apply(FormatOptions options, UnitFormatState state)
    {
        options.SetUnitTypeId(new ForgeTypeId(state.UnitTypeId));
        options.SetSymbolTypeId(new ForgeTypeId(state.SymbolTypeId));
        if (options.IsValidAccuracy(state.Accuracy))
        {
            options.Accuracy = state.Accuracy;
        }

        if (options.CanSuppressTrailingZeros())
        {
            options.SuppressTrailingZeros = state.SuppressTrailingZeros;
        }

        if (options.CanSuppressLeadingZeros())
        {
            options.SuppressLeadingZeros = state.SuppressLeadingZeros;
        }

        if (options.CanUsePlusPrefix())
        {
            options.UsePlusPrefix = state.UsePlusPrefix;
        }

        options.UseDigitGrouping = state.UseDigitGrouping;
        if (options.CanSuppressSpaces())
        {
            options.SuppressSpaces = state.SuppressSpaces;
        }
    }

    /// <summary>Applies one inverse operation of kind <see cref="UndoOperationKind.RestoreUnits"/>.</summary>
    public static void Undo(Document document, UndoOperation op)
    {
        if (op.ParameterKey is null || UnitFormatState.Decode(op.StringValue) is not { } state)
        {
            return;
        }

        Units units = document.GetUnits();
        var spec = new ForgeTypeId(op.ParameterKey);
        FormatOptions options = units.GetFormatOptions(spec);
        Apply(options, state);
        units.SetFormatOptions(spec, options);
        document.SetUnits(units);
    }
}
