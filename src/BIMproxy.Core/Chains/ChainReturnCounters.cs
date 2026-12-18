// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Core.Chains;

/// <summary>Values a <c>return</c> clause left out, reported with its result.</summary>
internal sealed class ChainReturnCounters
{
    public int Incomparable { get; set; }

    public int SkippedValues { get; set; }
}
