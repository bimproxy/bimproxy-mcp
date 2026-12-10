// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Revit.Compatibility;

/// <summary>
/// Compatibility layer: the only folder where Revit version differences and <c>#if REVIT20xx</c> symbols may appear.
/// </summary>
public static class RevitElements
{
    /// <summary>Creates the contract reference of an element (64-bit id on every supported version).</summary>
    public static ElementRef ToRef(Element element) => new(ToInt64(element.Id), element.UniqueId);

    /// <summary>Returns the 64-bit value of an id.</summary>
    public static long ToInt64(ElementId id) => id.Value;
}
