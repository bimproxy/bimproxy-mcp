// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace BIMproxy.Core.Chains;

/// <summary>A validated <c>return</c> clause, with every reference resolved against the step results.</summary>
internal sealed record ChainReturnPlan(
    ChainReturnSource Base,
    List<ChainJoinPlan> Joins,
    List<ChainConditionPlan> Conditions,
    List<ChainReturnField> GroupBy,
    bool Count,
    List<ChainReturnField> Sum,
    List<ChainReturnField> Min,
    List<ChainReturnField> Max,
    List<ChainReturnField> Select,
    int? Limit,
    bool HasAggregates);
