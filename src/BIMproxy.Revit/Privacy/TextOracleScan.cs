// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Privacy;

/// <summary>
/// Applies <see cref="TextOracleGuard"/> to filters that Revit evaluates on the real values (schedule filters, view
/// filters): at Protected a part or order comparison is refused when the parameter is harvested or any of its values in
/// the model holds a known sensitive value.
/// </summary>
internal static class TextOracleScan
{
    /// <summary>Refuses a text comparison on a parameter when it could reveal hidden text.</summary>
    /// <param name="document">Document</param>
    /// <param name="egress">Egress filter of the call</param>
    /// <param name="parameterId">Compared parameter, or an invalid id when the value is not a parameter</param>
    /// <param name="comparison">Kind of comparison</param>
    public static void Ensure(Document document, EgressFilter egress, ElementId? parameterId, TextComparison comparison)
    {
        // Equality and Open never need the scan.
        if (!TextOracleGuard.Refuses(comparison, egress.Level, valuesAliased: true))
        {
            return;
        }

        bool aliased = egress.Level == PrivacyLevel.Strict || IsAliased(document, egress, parameterId);
        TextOracleGuard.Ensure(comparison, egress.Level, aliased);
    }

    private static bool IsAliased(Document document, EgressFilter egress, ElementId? parameterId)
    {
        long id = parameterId is null ? -1 : RevitElements.ToInt64(parameterId);

        // Not a parameter (formula, combined field): its values cannot be scanned.
        if (id == -1)
        {
            return true;
        }

        if (id < -1 && SensitiveValueHarvester.IsHarvestedParameter((BuiltInParameter)id))
        {
            return true;
        }

        if (!TextOracleGuard.HasKnownValues(egress))
        {
            return false;
        }

        Definition? definition = id > 0 && document.GetElement(parameterId) is ParameterElement element ? element.GetDefinition() : null;
        if (id > 0 && definition is null)
        {
            return true;
        }

        using var collector = new FilteredElementCollector(document);
        collector.WherePasses(new LogicalOrFilter(new ElementIsElementTypeFilter(inverted: false), new ElementIsElementTypeFilter(inverted: true)))
            .WherePasses(new ElementParameterFilter(ParameterFilterRuleFactory.CreateHasValueParameterRule(parameterId)));
        foreach (Element candidate in collector)
        {
            Parameter? parameter = definition is null ? candidate.get_Parameter((BuiltInParameter)id) : candidate.get_Parameter(definition);
            if (parameter is { StorageType: StorageType.String, HasValue: true }
                && TextOracleGuard.ContainsKnownValue(egress, parameter.AsString()))
            {
                return true;
            }
        }

        return false;
    }
}
