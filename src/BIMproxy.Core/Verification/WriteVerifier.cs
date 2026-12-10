// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Core.Verification;

/// <summary>A rule of the verifier: its code and its function from facts to findings.</summary>
/// <param name="Code">Code of <see cref="WriteCheckCodes"/>.</param>
/// <param name="Find">The rule.</param>
/// <param name="UsesBudget">True for the rules that compare pairs (they report <c>time_budget</c> when the budget is spent).</param>
internal sealed record VerificationRule(string Code, Func<VerificationFacts, RuleBudget, IReadOnlyList<Finding>> Find, bool UsesBudget);

/// <summary>Turns the facts about a write into its <see cref="WriteCheck"/> (ADR 0031). Pure, deterministic, never throws on odd facts.</summary>
public static class WriteVerifier
{
    private static readonly IReadOnlyList<VerificationRule> DefaultRules =
    [
        new(WriteCheckCodes.RevitWarning, (f, _) => WarningRule.Find(f), false),
        new(WriteCheckCodes.Duplicate, DuplicateRule.Find, true),
        new(WriteCheckCodes.Overlap, OverlapRule.Find, true),
        new(WriteCheckCodes.WallEndNearMiss, WallEndNearMissRule.Find, true),
        new(WriteCheckCodes.OffAxis, (f, _) => OffAxisRule.Find(f), false),
        new(WriteCheckCodes.RoomNotEnclosed, (f, _) => RoomNotEnclosedRule.Find(f), false),
        new(WriteCheckCodes.RoomNotPlaced, (f, _) => RoomNotPlacedRule.Find(f), false),
        new(WriteCheckCodes.HostMissing, (f, _) => HostMissingRule.Find(f), false),
        new(WriteCheckCodes.NoLevel, (f, _) => NoLevelRule.Find(f), false),
        new(WriteCheckCodes.OffCharter, (f, _) => CharterRule.Find(f), false),
    ];

    /// <summary>Evaluates the facts with the default work caps.</summary>
    /// <param name="facts">Facts read by the probes.</param>
    /// <returns>The report, or null when no rule applies to the facts and there is no warning.</returns>
    public static WriteCheck? Evaluate(VerificationFacts facts) => Evaluate(facts, new VerificationOptions());

    /// <summary>Evaluates the facts with the given work caps.</summary>
    /// <param name="facts">Facts read by the probes.</param>
    /// <param name="options">Work caps.</param>
    /// <returns>The report, or null when no rule applies to the facts and there is no warning.</returns>
    public static WriteCheck? Evaluate(VerificationFacts facts, VerificationOptions options) => Evaluate(facts, options, DefaultRules);

    internal static WriteCheck? Evaluate(VerificationFacts facts, VerificationOptions options, IReadOnlyList<VerificationRule> rules)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        if (!Applies(facts))
        {
            return null;
        }

        var found = new Dictionary<string, List<Finding>>();
        var skipped = new List<WriteCheckSkipped>();
        foreach (SampleFact s in facts.Samples ?? [])
        {
            skipped.Add(new WriteCheckSkipped(s.Reason, s.Code, s.Examined > 0 || s.Total > 0 ? s.Examined : null, s.Examined > 0 || s.Total > 0 ? s.Total : null));
        }

        foreach (VerificationRule rule in rules)
        {
            var budget = new RuleBudget(rule.Code == WriteCheckCodes.Duplicate ? options.MaxDuplicateComparisons : options.MaxWallComparisons);
            try
            {
                found[rule.Code] = rule.Find(facts, budget).ToList();
            }
#pragma warning disable CA1031 // A rule never takes the write down: any failure becomes a probe_failed entry (ADR 0031 section 2).
            catch (Exception)
#pragma warning restore CA1031
            {
                // A rule never takes the write down: the report says it did not run (ADR 0031 section 2).
                found[rule.Code] = [];
                skipped.Add(new WriteCheckSkipped(WriteCheckSkipReasons.ProbeFailed, rule.Code));
                continue;
            }

            if (budget.Exhausted)
            {
                skipped.Add(new WriteCheckSkipped(WriteCheckSkipReasons.TimeBudget, rule.Code));
            }
        }

        RemoveReportedTwice(found);
        var issues = new List<WriteCheckIssue>();
        int room = WriteCheck.MaxItems;
        foreach (VerificationRule rule in rules)
        {
            List<Finding> list = Of(found, rule.Code)
                .OrderBy(f => f.MinId)
                .ThenBy(f => f.AllIds.Count == 0 ? long.MaxValue : f.AllIds[0])
                .ThenBy(f => f.Measure ?? 0)
                .ThenBy(f => f.Detail?.Value ?? string.Empty, StringComparer.Ordinal)
                .ToList();
            if (list.Count == 0)
            {
                continue;
            }

            List<WriteCheckItem> items = list.Take(room).Select(ToItem).ToList();
            room -= items.Count;
            issues.Add(new WriteCheckIssue(rule.Code, list.Count, VerificationFixes.For(rule.Code), items));
        }

        return new WriteCheck(
            issues.Count == 0,
            facts.ExaminedCount,
            issues.Count == 0 ? null : issues,
            skipped.Count == 0 ? null : skipped);
    }

    private static bool Applies(VerificationFacts f) =>
        f.TouchedWalls.Count > 0 || f.TouchedRooms.Count > 0 || f.TouchedHosted.Count > 0 || f.TouchedLevelBased.Count > 0
        || f.TouchedDuplicateCandidates.Count > 0 || f.Warnings.Count > 0 || f.Samples.Count > 0
        || (f.Charter is not null && f.TouchedTypes.Count > 0);

    private static WriteCheckItem ToItem(Finding f) =>
        new(f.AllIds.Take(WriteCheck.MaxIdsPerItem).ToList(), f.At, f.Measure, f.Detail);

    // ADR 0031 section 4: a finding on the same set of elements as a Revit warning is not reported again; an overlap on the
    // very set of a duplicate group is the same finding (the duplicate says more).
    private static void RemoveReportedTwice(Dictionary<string, List<Finding>> found)
    {
        var warned = new HashSet<string>(Of(found, WriteCheckCodes.RevitWarning).Where(f => f.AllIds.Count > 0).Select(Key));
        foreach (KeyValuePair<string, List<Finding>> entry in found.ToList())
        {
            if (entry.Key != WriteCheckCodes.RevitWarning)
            {
                found[entry.Key] = entry.Value.Where(f => !warned.Contains(Key(f))).ToList();
            }
        }

        var duplicates = new HashSet<string>(Of(found, WriteCheckCodes.Duplicate).Select(Key));
        found[WriteCheckCodes.Overlap] = Of(found, WriteCheckCodes.Overlap).Where(f => !duplicates.Contains(Key(f))).ToList();
    }

    private static List<Finding> Of(Dictionary<string, List<Finding>> found, string code) => found.TryGetValue(code, out List<Finding>? list) ? list : [];

    private static string Key(Finding f) => string.Join(",", f.AllIds.Distinct().OrderBy(id => id));
}
