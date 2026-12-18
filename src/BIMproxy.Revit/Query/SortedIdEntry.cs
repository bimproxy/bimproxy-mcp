// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace BIMproxy.Revit.Query;

/// <summary>Sorted candidate ids of one query at one model version.</summary>
internal sealed record SortedIdEntry(string Version, List<long> Ids, List<ResolvedParameterFilter> InMemoryFilters);
