// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Core.Chains;

/// <summary>A resolved join of a <c>return</c> clause.</summary>
internal sealed record ChainJoinPlan(ChainReturnSource Source, ChainReturnField On, ChainReturnField EqualsField, ChainJoinKind Kind, string Alias);
