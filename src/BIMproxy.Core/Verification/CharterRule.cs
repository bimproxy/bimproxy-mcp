// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Verification;

/// <summary>
/// `off_charter`: a touched element uses a type the practice charter does not allow for its category (ADR 0034). One finding per
/// category and type, holding the ids of the elements; the finding names no type. Costs nothing without a charter. Informs only.
/// </summary>
internal static class CharterRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts)
    {
        if (facts.Charter is not { HasTypeRules: true } charter || facts.TouchedTypes.Count == 0)
        {
            return [];
        }

        return facts.TouchedTypes
            .Where(t => !charter.IsTypeAllowed(t.CategoryId, t.CategoryName, t.TypeName))
            .GroupBy(t => (t.CategoryId, t.TypeName.ToUpperInvariant()))
            .Select(g => new Finding(g.Select(t => t.Id).Distinct().OrderBy(id => id).ToList()))
            .ToList();
    }
}
