// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;

namespace BIMproxy.Core.Verification;

/// <summary>`duplicate`: a touched candidate is in a group of elements at the same place (same category, type, kind, position).</summary>
internal static class DuplicateRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts, RuleBudget budget)
    {
        var byId = new Dictionary<long, DuplicateCandidate>();
        var touched = new HashSet<long>();
        foreach (DuplicateCandidate c in facts.TouchedDuplicateCandidates)
        {
            byId[c.Id] = c;
            touched.Add(c.Id);
        }

        foreach (DuplicateCandidate c in facts.NeighbourDuplicateCandidates)
        {
            if (!byId.ContainsKey(c.Id))
            {
                byId[c.Id] = c;
            }
        }

        if (touched.Count == 0)
        {
            return [];
        }

        IReadOnlyList<IReadOnlyList<long>> groups = RelationshipRules.FindDuplicateGroups(
            byId.Values.OrderBy(c => c.Id).ToList(),
            RelationshipLimits.DefaultDuplicateToleranceMetres,
            (int)System.Math.Min(budget.Remaining, int.MaxValue),
            CancellationToken.None,
            out bool capped);
        if (capped)
        {
            budget.Exhausted = true;
        }

        var findings = new List<Finding>();
        foreach (IReadOnlyList<long> group in groups)
        {
            if (!group.Any(touched.Contains))
            {
                continue;
            }

            List<long> ids = group.Where(touched.Contains).Concat(group.Where(id => !touched.Contains(id))).ToList();
            DuplicateCandidate first = byId[ids[0]];
            double[] at = first.IsCurve
                ? WallLine.Round((first.X1 + first.X2) / 2, (first.Y1 + first.Y2) / 2, (first.Z1 + first.Z2) / 2)
                : WallLine.Round(first.X1, first.Y1, first.Z1);
            findings.Add(new Finding(ids, at));
        }

        return findings;
    }
}
