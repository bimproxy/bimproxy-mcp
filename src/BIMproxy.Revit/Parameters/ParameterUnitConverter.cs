// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;
using BIMproxy.Core.Units;

namespace BIMproxy.Revit.Parameters;

/// <summary>
/// Converts Revit double parameter values from internal units to canonical SI units (metres, m2, m3, degrees)
/// or the parameter's project display unit, returning both the rounded numeric value and its <c>ForgeTypeId.TypeId</c>.
/// </summary>
internal static class ParameterUnitConverter
{
    /// <summary>Converts a double parameter with a value into a finite rounded number and optional Forge unit id.</summary>
    /// <param name="doc">Owning Revit document.</param>
    /// <param name="parameter">Double parameter with <c>HasValue == true</c>.</param>
    /// <returns>The converted finite value (or null if non-finite) and the Forge unit type id (or null if unitless).</returns>
    public static (double? Value, string? UnitTypeId) ConvertDouble(Document doc, Parameter parameter)
    {
        if (doc is null)
        {
            throw new ArgumentNullException(nameof(doc));
        }

        if (parameter is null)
        {
            throw new ArgumentNullException(nameof(parameter));
        }

        double rawInternal = parameter.AsDouble();
        if (double.IsNaN(rawInternal) || double.IsInfinity(rawInternal))
        {
            return (null, null);
        }

        (ForgeTypeId? targetUnit, ParameterQuantityKind kind) = ResolveTargetUnit(doc, parameter);
        if (targetUnit is not null && !targetUnit.Empty() && UnitUtils.IsUnit(targetUnit))
        {
            double converted = UnitUtils.ConvertFromInternalUnits(rawInternal, targetUnit);
            return Quantities.TryRoundFinite(converted, kind, out double rounded)
                ? (rounded, targetUnit.TypeId)
                : (null, targetUnit.TypeId);
        }

        return Quantities.TryRoundFinite(rawInternal, ParameterQuantityKind.Other, out double rawRounded)
            ? (rawRounded, null)
            : (null, null);
    }

    private static (ForgeTypeId? Unit, ParameterQuantityKind Kind) ResolveTargetUnit(Document doc, Parameter parameter)
    {
        ForgeTypeId? dataType = parameter.Definition?.GetDataType();
        if (dataType is not null && !dataType.Empty() && UnitUtils.IsMeasurableSpec(dataType))
        {
            if (dataType == SpecTypeId.Length && UnitUtils.IsValidUnit(dataType, UnitTypeId.Meters))
            {
                return (UnitTypeId.Meters, ParameterQuantityKind.Length);
            }

            if (dataType == SpecTypeId.Area && UnitUtils.IsValidUnit(dataType, UnitTypeId.SquareMeters))
            {
                return (UnitTypeId.SquareMeters, ParameterQuantityKind.Area);
            }

            if (dataType == SpecTypeId.Volume && UnitUtils.IsValidUnit(dataType, UnitTypeId.CubicMeters))
            {
                return (UnitTypeId.CubicMeters, ParameterQuantityKind.Volume);
            }

            if (dataType == SpecTypeId.Angle && UnitUtils.IsValidUnit(dataType, UnitTypeId.Degrees))
            {
                // Degrees, like set_parameters and apply_parameter_table: what is read can be written back unchanged.
                return (UnitTypeId.Degrees, ParameterQuantityKind.Angle);
            }

            ForgeTypeId? parameterUnit = TryGetParameterUnitTypeId(parameter);
            if (parameterUnit is not null && !parameterUnit.Empty())
            {
                return (parameterUnit, ParameterQuantityKind.Other);
            }

            ForgeTypeId? formatUnit = TryGetDocumentFormatUnit(doc, dataType);
            if (formatUnit is not null && !formatUnit.Empty())
            {
                return (formatUnit, ParameterQuantityKind.Other);
            }

            return (null, ParameterQuantityKind.Other);
        }

        ForgeTypeId? fallbackUnit = TryGetParameterUnitTypeId(parameter);
        return fallbackUnit is not null && !fallbackUnit.Empty()
            ? (fallbackUnit, ParameterQuantityKind.Other)
            : (null, ParameterQuantityKind.Other);
    }

    private static ForgeTypeId? TryGetParameterUnitTypeId(Parameter parameter)
    {
        try
        {
            return parameter.GetUnitTypeId();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revit throws InvalidOperationException when the parameter is not quantified by a unit.
            return null;
        }
    }

    private static ForgeTypeId? TryGetDocumentFormatUnit(Document doc, ForgeTypeId specTypeId)
    {
        try
        {
            return doc.GetUnits().GetFormatOptions(specTypeId).GetUnitTypeId();
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Some measurable specs have no document-level FormatOptions entry.
            return null;
        }
    }
}
