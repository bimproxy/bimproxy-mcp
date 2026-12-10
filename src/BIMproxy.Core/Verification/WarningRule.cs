// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Verification;

/// <summary>`revit_warning`: one item per warning Revit raised during the write. Always reported.</summary>
internal static class WarningRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts) =>
        facts.Warnings
            .Select(w => new Finding(w.ElementIds.Where(id => id > 0).Distinct().ToList(), Detail: w.Text))
            .ToList();
}
