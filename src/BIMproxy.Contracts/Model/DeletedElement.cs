// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Model;

/// <summary>
/// Reference to a deleted Revit element. Only its 64-bit <c>ElementId</c> is known because the element no longer
/// exists in the document to resolve a <c>UniqueId</c>.
/// </summary>
/// <param name="Id">The 64-bit ElementId value.</param>
public sealed record DeletedElement(long Id);
