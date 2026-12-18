// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Chains;

/// <summary>Evaluates the <c>return</c> clause of <c>read_chain</c> over the step results (ADR 0030 §1, §3).</summary>
public static class ChainReturnEvaluator
{
    /// <summary>Evaluates a <c>return</c> clause.</summary>
    public static ChainReturnResult Evaluate(ChainReturnSpec spec, IReadOnlyList<ChainStepResult> steps, PrivacyLevel privacy)
    {
        if (spec is null)
        {
            throw new ArgumentNullException(nameof(spec));
        }

        if (steps is null)
        {
            throw new ArgumentNullException(nameof(steps));
        }

        ChainReturnPlan plan = ChainReturnPlanner.Build(spec, steps, privacy);
        var counters = new ChainReturnCounters();
        List<ChainReturnRow> rows = ChainReturnRows.Select(plan, counters);
        return ChainReturnWriter.Write(plan, rows, counters);
    }
}
