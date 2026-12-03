// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Revit.Compatibility;

/// <summary>
/// Compatibility layer: the only folder where Revit version differences and <c>#if REVIT20xx</c> symbols may appear.
/// See docs/adr/0014-revit-compatibility-layer.md for the list of handled differences.
/// </summary>
public static class RevitElements
{
    /// <summary>Creates the contract reference of an element (64-bit id on every supported version).</summary>
    /// <param name="element">The element.</param>
    /// <returns>The reference.</returns>
    public static ElementRef ToRef(Element element) => new(ToInt64(element.Id), element.UniqueId);

    /// <summary>Returns the 64-bit value of an id. <c>ElementId.Value</c> exists since Revit 2024 (our minimum).</summary>
    /// <param name="id">The id.</param>
    /// <returns>The 64-bit value.</returns>
    public static long ToInt64(ElementId id) => id.Value;
}
