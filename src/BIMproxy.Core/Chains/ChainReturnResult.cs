// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Core.Chains;

/// <summary>The result of a <c>return</c> clause.</summary>
/// <param name="Data">The derived data: <c>rows</c>, <c>groups</c> or totals, with counters.</param>
/// <param name="ModelFields">Fields of <paramref name="Data"/> that are copies of model text, with the class of their source field.</param>
public sealed record ChainReturnResult(JsonElement Data, IReadOnlyList<ModelField> ModelFields);
