// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Data class of an element name returned by <c>get_element</c> (ADR 0016).
/// Room, area and space names are typed by the user (<see cref="DataClass.FreeText"/>); other names are <see cref="DataClass.Technical"/>.
/// </summary>
public static class ElementNameClass
{
    /// <summary>Returns the data class of the name of an element of the given category.</summary>
    /// <param name="builtInCategory">
    /// Built-in category id of the element (<c>OST_Rooms</c>, ...), or null or empty when it has none.
    /// </param>
    /// <returns><see cref="DataClass.FreeText"/> for rooms, areas and spaces, else <see cref="DataClass.Technical"/>.</returns>
    public static DataClass For(string? builtInCategory) =>
        string.Equals(builtInCategory, "OST_Rooms", StringComparison.Ordinal)
        || string.Equals(builtInCategory, "OST_Areas", StringComparison.Ordinal)
        || string.Equals(builtInCategory, "OST_MEPSpaces", StringComparison.Ordinal)
            ? DataClass.FreeText
            : DataClass.Technical;
}
