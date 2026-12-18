// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;

namespace BIMproxy.Core.Chains;

/// <summary>A resolved <c>where</c> condition: the field compared with a constant or with another field.</summary>
internal sealed record ChainConditionPlan(ChainReturnField Field, ChainComparison Op, JsonElement? Value, ChainReturnField? Other, ChainResolvedTolerance? Tolerance);
