// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Start-up self-check of the privacy core. Accent folding relies on the platform's Unicode data: a process that runs
/// without it (for example with invariant globalization) would let accented personal data ("Maître Garnier", "Zürich")
/// through. A process that fails the check must not serve anything (fail-closed).
/// </summary>
public static class PrivacySelfCheck
{
    /// <summary>Runs the check.</summary>
    /// <returns>True when accented sensitive values are found and replaced as expected.</returns>
    public static bool Run()
    {
        try
        {
            if (TextNormalizer.Normalize("Maître Garnier") != "MAITRE GARNIER"
                || TextNormalizer.Normalize("Zürich") != "ZURICH"
                || TextNormalizer.Normalize("Société Générale") != "SOCIETE GENERALE")
            {
                return false;
            }

            var aliases = new AliasTable();
            _ = aliases.GetOrAdd("Maître Garnier", Aliases.Person);
            _ = aliases.GetOrAdd("Zürich", Aliases.Location);
            var filter = new EgressFilter(PrivacyLevel.Protected, aliases);
            string text = filter.FilterTechnicalText("Contact: MAITRE GARNIER, zurich");
            return text.IndexOf("GARNIER", StringComparison.OrdinalIgnoreCase) < 0 && text.IndexOf("zurich", StringComparison.OrdinalIgnoreCase) < 0;
        }
#pragma warning disable CA1031 // A failing check is a failed check, whatever the cause.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }
}
