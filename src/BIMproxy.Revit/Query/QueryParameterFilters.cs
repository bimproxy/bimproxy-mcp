// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Parameters;

namespace BIMproxy.Revit.Query;

/// <summary>
/// Evaluates resolved parameter filters: as <see cref="ParameterFilterRuleFactory"/> rules pushed down to the collector
/// when the storage type allows it, otherwise in memory on each candidate, with filter values in SI units.
/// </summary>
internal static class QueryParameterFilters
{
    /// <summary>Builds the collector rule of <paramref name="rf"/> when its storage type is known.</summary>
    public static bool TryBuildRuleDirectly(Document doc, ResolvedParameterFilter rf, out FilterRule? rule)
    {
        rule = null;
        ValidatedParameterFilter filter = rf.Filter;
        ResolvedQueryParameter param = rf.Parameter;

        // Revit would compare the hidden text: evaluated in memory on the aliased text.
        if (rf.CompareVisible)
        {
            return false;
        }

        if (filter.Op == QueryOperator.HasValue)
        {
            rule = ParameterFilterRuleFactory.CreateHasValueParameterRule(param.ParameterId);
            return true;
        }

        if (filter.Op == QueryOperator.HasNoValue)
        {
            rule = ParameterFilterRuleFactory.CreateHasNoValueParameterRule(param.ParameterId);
            return true;
        }

        if (param.KnownStorageKind is not { } kind)
        {
            return false;
        }

        switch (kind)
        {
            case ParameterStorageKind.Text:
                return filter.Value.TryAsString(out string text)
                    && TryCreateStringRule(param.ParameterId, filter.Op, text, out rule);

            case ParameterStorageKind.WholeNumber:
                return filter.Value.TryAsInt32(out int intVal)
                    && TryCreateIntegerRule(param.ParameterId, filter.Op, intVal, out rule);

            case ParameterStorageKind.ElementId:
                return filter.Value.TryAsInt64(out long elemId)
                    && TryCreateElementIdRule(param.ParameterId, filter.Op, new ElementId(elemId), out rule);

            case ParameterStorageKind.RealNumber:
                if (param.KnownDataType is not null && filter.Value.TryAsDouble(out double siValue))
                {
                    (double internalValue, double internalTolerance) = ConvertSiToInternal(doc, param.KnownDataType, siValue);
                    return TryCreateDoubleRule(param.ParameterId, filter.Op, internalValue, internalTolerance, out rule);
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>Probes the storage type on a candidate and narrows <paramref name="candidateIds"/> with the rule; false leaves the filter for in-memory evaluation.</summary>
    public static bool TryProbeAndPushDown(
        Document doc,
        ref ICollection<ElementId> candidateIds,
        ResolvedParameterFilter rf)
    {
        Parameter? sample = ProbeSampleParameter(doc, candidateIds, rf.Parameter);
        if (sample is null)
        {
            // No candidate has this parameter: validate if storage kind was unknown, and leave for in-memory evaluation.
            return false;
        }

        ParameterStorageKind storageKind = DocumentParameterCatalog.MapStorageType(sample.StorageType);
        ParameterFilterEvaluator.ValidateForStorageType(rf.Filter, storageKind);
        if (rf.CompareVisible)
        {
            return false;
        }

        FilterRule? rule = null;
        bool built = storageKind switch
        {
            ParameterStorageKind.Text when rf.Filter.Value.TryAsString(out string text) =>
                TryCreateStringRule(rf.Parameter.ParameterId, rf.Filter.Op, text, out rule),
            ParameterStorageKind.WholeNumber when rf.Filter.Value.TryAsInt32(out int intVal) =>
                TryCreateIntegerRule(rf.Parameter.ParameterId, rf.Filter.Op, intVal, out rule),
            ParameterStorageKind.ElementId when rf.Filter.Value.TryAsInt64(out long elemId) =>
                TryCreateElementIdRule(rf.Parameter.ParameterId, rf.Filter.Op, new ElementId(elemId), out rule),
            ParameterStorageKind.RealNumber when rf.Filter.Value.TryAsDouble(out double siValue) =>
                TryCreateDoubleRuleFromSample(doc, sample, rf.Parameter.ParameterId, rf.Filter.Op, siValue, out rule),
            _ => false,
        };

        if (!built || rule is null)
        {
            return false;
        }

        using var narrowing = new FilteredElementCollector(doc, candidateIds);
        narrowing.WherePasses(new ElementParameterFilter(rule));
        candidateIds = narrowing.ToElementIds();
        return true;
    }

    private static Parameter? ProbeSampleParameter(
        Document doc,
        ICollection<ElementId> candidateIds,
        ResolvedQueryParameter parameter)
    {
        using (var probeCollector = new FilteredElementCollector(doc, candidateIds))
        {
            probeCollector.WherePasses(new ElementParameterFilter(
                ParameterFilterRuleFactory.CreateHasValueParameterRule(parameter.ParameterId)));
            Element? firstWithValue = probeCollector.FirstElement();
            if (firstWithValue is not null)
            {
                ElementType? firstType = QueryElementProjector.GetElementType(doc, firstWithValue);
                Parameter? found = parameter.FindOn(firstWithValue, firstType, out _);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        // Fallback: inspect up to 16 candidates directly.
        int inspected = 0;
        foreach (ElementId id in candidateIds)
        {
            Element? element = doc.GetElement(id);
            if (element is not null)
            {
                ElementType? elementType = QueryElementProjector.GetElementType(doc, element);
                Parameter? found = parameter.FindOn(element, elementType, out _);
                if (found is not null)
                {
                    return found;
                }
            }

            inspected++;
            if (inspected >= 16)
            {
                break;
            }
        }

        return null;
    }

    private static bool TryCreateStringRule(ElementId paramId, QueryOperator op, string value, out FilterRule? rule)
    {
        rule = op switch
        {
            QueryOperator.Eq => ParameterFilterRuleFactory.CreateEqualsRule(paramId, value),
            QueryOperator.Ne => ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, value),
            QueryOperator.Lt => ParameterFilterRuleFactory.CreateLessRule(paramId, value),
            QueryOperator.Le => ParameterFilterRuleFactory.CreateLessOrEqualRule(paramId, value),
            QueryOperator.Gt => ParameterFilterRuleFactory.CreateGreaterRule(paramId, value),
            QueryOperator.Ge => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(paramId, value),
            QueryOperator.Contains => ParameterFilterRuleFactory.CreateContainsRule(paramId, value),
            QueryOperator.StartsWith => ParameterFilterRuleFactory.CreateBeginsWithRule(paramId, value),
            _ => null,
        };
        return rule is not null;
    }

    private static bool TryCreateIntegerRule(ElementId paramId, QueryOperator op, int value, out FilterRule? rule)
    {
        rule = op switch
        {
            QueryOperator.Eq => ParameterFilterRuleFactory.CreateEqualsRule(paramId, value),
            QueryOperator.Ne => ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, value),
            QueryOperator.Lt => ParameterFilterRuleFactory.CreateLessRule(paramId, value),
            QueryOperator.Le => ParameterFilterRuleFactory.CreateLessOrEqualRule(paramId, value),
            QueryOperator.Gt => ParameterFilterRuleFactory.CreateGreaterRule(paramId, value),
            QueryOperator.Ge => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(paramId, value),
            _ => null,
        };
        return rule is not null;
    }

    private static bool TryCreateElementIdRule(ElementId paramId, QueryOperator op, ElementId value, out FilterRule? rule)
    {
        rule = op switch
        {
            QueryOperator.Eq => ParameterFilterRuleFactory.CreateEqualsRule(paramId, value),
            QueryOperator.Ne => ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, value),
            _ => null,
        };
        return rule is not null;
    }

    private static bool TryCreateDoubleRuleFromSample(
        Document doc,
        Parameter sample,
        ElementId paramId,
        QueryOperator op,
        double siValue,
        out FilterRule? rule)
    {
        ForgeTypeId? targetUnit = ResolveSiUnit(doc, sample);
        (double internalValue, double internalTolerance) = ConvertValueWithUnit(siValue, targetUnit);
        return TryCreateDoubleRule(paramId, op, internalValue, internalTolerance, out rule);
    }

    private static bool TryCreateDoubleRule(
        ElementId paramId,
        QueryOperator op,
        double internalValue,
        double internalTolerance,
        out FilterRule? rule)
    {
        rule = op switch
        {
            QueryOperator.Eq => ParameterFilterRuleFactory.CreateEqualsRule(paramId, internalValue, internalTolerance),
            QueryOperator.Ne => ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, internalValue, internalTolerance),
            QueryOperator.Lt => ParameterFilterRuleFactory.CreateLessRule(paramId, internalValue, internalTolerance),
            QueryOperator.Le => ParameterFilterRuleFactory.CreateLessOrEqualRule(paramId, internalValue, internalTolerance),
            QueryOperator.Gt => ParameterFilterRuleFactory.CreateGreaterRule(paramId, internalValue, internalTolerance),
            QueryOperator.Ge => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(paramId, internalValue, internalTolerance),
            _ => null,
        };
        return rule is not null;
    }

    private static (double InternalValue, double InternalTolerance) ConvertSiToInternal(
        Document doc,
        ForgeTypeId dataType,
        double siValue)
    {
        ForgeTypeId? unit = ResolveUnitForDataType(doc, dataType);
        return ConvertValueWithUnit(siValue, unit);
    }

    private static (double InternalValue, double InternalTolerance) ConvertValueWithUnit(double siValue, ForgeTypeId? unit)
    {
        if (unit is not null && !unit.Empty() && UnitUtils.IsUnit(unit))
        {
            double internalValue = UnitUtils.ConvertToInternalUnits(siValue, unit);
            double internalTolerance = Math.Abs(UnitUtils.ConvertToInternalUnits(ParameterFilterEvaluator.DoubleTolerance, unit)
                - UnitUtils.ConvertToInternalUnits(0.0, unit));
            if (internalTolerance <= 0 || double.IsNaN(internalTolerance) || double.IsInfinity(internalTolerance))
            {
                internalTolerance = ParameterFilterEvaluator.DoubleTolerance;
            }

            return (internalValue, internalTolerance);
        }

        return (siValue, ParameterFilterEvaluator.DoubleTolerance);
    }

    private static ForgeTypeId? ResolveSiUnit(Document doc, Parameter parameter)
    {
        ForgeTypeId? dataType = parameter.Definition?.GetDataType();
        if (dataType is not null && !dataType.Empty() && UnitUtils.IsMeasurableSpec(dataType))
        {
            ForgeTypeId? canonical = ResolveCanonicalSiUnit(dataType);
            if (canonical is not null)
            {
                return canonical;
            }

            ForgeTypeId? parameterUnit = ParameterUnitConverter.TryGetParameterUnitTypeId(parameter);
            if (parameterUnit is not null && !parameterUnit.Empty())
            {
                return parameterUnit;
            }

            return ResolveUnitForDataType(doc, dataType);
        }

        return ParameterUnitConverter.TryGetParameterUnitTypeId(parameter);
    }

    private static ForgeTypeId? ResolveUnitForDataType(Document doc, ForgeTypeId dataType)
    {
        if (!UnitUtils.IsMeasurableSpec(dataType))
        {
            return null;
        }

        ForgeTypeId? canonical = ResolveCanonicalSiUnit(dataType);
        if (canonical is not null)
        {
            return canonical;
        }

        return ParameterUnitConverter.TryGetDocumentFormatUnit(doc, dataType);
    }

    private static ForgeTypeId? ResolveCanonicalSiUnit(ForgeTypeId dataType)
    {
        if (dataType == SpecTypeId.Length && UnitUtils.IsValidUnit(dataType, UnitTypeId.Meters))
        {
            return UnitTypeId.Meters;
        }

        if (dataType == SpecTypeId.Area && UnitUtils.IsValidUnit(dataType, UnitTypeId.SquareMeters))
        {
            return UnitTypeId.SquareMeters;
        }

        if (dataType == SpecTypeId.Volume && UnitUtils.IsValidUnit(dataType, UnitTypeId.CubicMeters))
        {
            return UnitTypeId.CubicMeters;
        }

        if (dataType == SpecTypeId.Angle && UnitUtils.IsValidUnit(dataType, UnitTypeId.Degrees))
        {
            return UnitTypeId.Degrees;
        }

        return null;
    }

    /// <summary>Evaluates <paramref name="filters"/> in memory on <paramref name="element"/>.</summary>
    public static bool MatchesInMemoryParameters(
        Document doc,
        Element element,
        List<ResolvedParameterFilter> filters,
        EgressFilter? visible)
    {
        ElementType? elementType = null;
        bool typeLoaded = false;

        for (int i = 0; i < filters.Count; i++)
        {
            ResolvedParameterFilter rf = filters[i];
            if (!typeLoaded)
            {
                elementType = QueryElementProjector.GetElementType(doc, element);
                typeLoaded = true;
            }

            Parameter? param = rf.Parameter.FindOn(element, elementType, out _);
            if (param is null)
            {
                return false;
            }

            if (!EvaluateParameterInMemory(doc, param, rf.Filter, rf.CompareVisible ? visible : null))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EvaluateParameterInMemory(Document doc, Parameter parameter, ValidatedParameterFilter filter, EgressFilter? visible)
    {
        ParameterStorageKind storageKind = DocumentParameterCatalog.MapStorageType(parameter.StorageType);
        ParameterFilterEvaluator.ValidateForStorageType(filter, storageKind);

        switch (storageKind)
        {
            case ParameterStorageKind.Text:
                string? rawText = parameter.HasValue ? parameter.AsString() : null;
                if (filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue)
                {
                    return ParameterFilterEvaluator.EvaluatePresence(filter.Op, parameterExists: true, !string.IsNullOrEmpty(rawText));
                }

                if (!filter.Value.TryAsString(out string expectedText))
                {
                    return false;
                }

                return visible is null
                    ? ParameterFilterEvaluator.EvaluateString(rawText, filter.Op, expectedText)
                    : ParameterFilterEvaluator.EvaluateString(
                        rawText is null ? null : TextOracleGuard.VisibleText(visible, rawText),
                        filter.Op,
                        TextOracleGuard.VisibleText(visible, expectedText));

            case ParameterStorageKind.WholeNumber:
                int? actualInt = parameter.HasValue ? parameter.AsInteger() : null;
                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    ? ParameterFilterEvaluator.EvaluatePresence(filter.Op, parameterExists: true, actualInt.HasValue)
                    : filter.Value.TryAsInt32(out int expectedInt)
                        && ParameterFilterEvaluator.EvaluateInteger(actualInt, filter.Op, expectedInt);

            case ParameterStorageKind.RealNumber:
                double? actualDouble = null;
                if (parameter.HasValue)
                {
                    double raw = parameter.AsDouble();
                    if (!double.IsNaN(raw) && !double.IsInfinity(raw))
                    {
                        ForgeTypeId? unit = ResolveSiUnit(doc, parameter);
                        actualDouble = unit is not null && !unit.Empty() && UnitUtils.IsUnit(unit)
                            ? UnitUtils.ConvertFromInternalUnits(raw, unit)
                            : raw;
                    }
                }

                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    ? ParameterFilterEvaluator.EvaluatePresence(filter.Op, parameterExists: true, actualDouble.HasValue)
                    : filter.Value.TryAsDouble(out double expectedDouble)
                        && ParameterFilterEvaluator.EvaluateDouble(actualDouble, filter.Op, expectedDouble);

            case ParameterStorageKind.ElementId:
                long? actualId = parameter.HasValue && parameter.AsElementId() is { } eid
                    ? RevitElements.ToInt64(eid)
                    : null;
                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    ? ParameterFilterEvaluator.EvaluateElementId(actualId, filter.Op, 0)
                    : filter.Op == QueryOperator.In
                        ? filter.Value.TryAsIdList(out IReadOnlyList<long> expectedIds)
                            && ParameterFilterEvaluator.EvaluateElementId(actualId, filter.Op, 0, expectedIds)
                        : filter.Value.TryAsInt64(out long expectedId)
                            && ParameterFilterEvaluator.EvaluateElementId(actualId, filter.Op, expectedId);

            default:
                return filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue
                    && ParameterFilterEvaluator.EvaluatePresence(filter.Op, parameterExists: true, parameter.HasValue);
        }
    }
}
