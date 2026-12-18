// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Core.Chains;

/// <summary>A validated tolerance: an absolute amount, or a fraction of the right-hand operand.</summary>
internal sealed record ChainResolvedTolerance(decimal Amount, bool IsRelative);
