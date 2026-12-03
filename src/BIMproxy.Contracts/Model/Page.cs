// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace BIMproxy.Contracts.Model;

/// <summary>One page of results. Pagination is mandatory for every list.</summary>
/// <typeparam name="T">Item type.</typeparam>
/// <param name="Items">Items of this page.</param>
/// <param name="TotalCount">Total number of items across all pages.</param>
/// <param name="NextCursor">Cursor to pass as <c>cursor</c> to get the next page; null on the last page.</param>
public sealed record Page<T>(IReadOnlyList<T> Items, int TotalCount, string? NextCursor);
