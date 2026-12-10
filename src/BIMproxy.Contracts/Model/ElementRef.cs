// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Model;

/// <summary>
/// Reference to a Revit element. Always carries both identifiers: <c>id</c> (64-bit ElementId, fast but
/// session-scoped and reusable) and <c>uniqueId</c> (stable across sessions). Writers validate both.
/// </summary>
public sealed record ElementRef(long Id, string UniqueId);

/// <summary>
/// Compact reference to a Revit element in list responses: the 64-bit <c>id</c> only, plus the <c>uniqueId</c>
/// when the caller asked for it. Use <see cref="ElementRef"/> when both identifiers are always needed.
/// </summary>
public sealed record CompactElementRef(long Id, string? UniqueId = null);
