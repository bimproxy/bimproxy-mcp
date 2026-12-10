// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Writes;

/// <summary>Which elements Revit touches on its own while a write runs.</summary>
public static class InternalElementRules
{
    /// <summary>Revit class name of a plain element with no specific wrapper (the system data elements).</summary>
    public const string PlainElementClass = "Element";

    /// <summary>Returns true when an element is internal data that Revit or BIMproxy touches and the user never modelled.</summary>
    public static bool IsInternal(bool hasCategory, string? className)
    {
        if (hasCategory || string.IsNullOrEmpty(className))
        {
            return false;
        }

        return string.Equals(className, PlainElementClass, StringComparison.Ordinal)
            || string.Equals(className, "DataStorage", StringComparison.Ordinal)
            || string.Equals(className, "SketchPlane", StringComparison.Ordinal);
    }
}
