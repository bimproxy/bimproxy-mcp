// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Tools.Elements;

namespace BIMproxy.Revit.Query;

/// <summary>Outcome of executing a validated element query in Revit.</summary>
public sealed record ElementQueryExecutionResult(
    QueryElementsResult Result,
    bool PartialScan);
