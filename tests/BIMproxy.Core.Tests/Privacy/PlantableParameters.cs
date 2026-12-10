// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Revit.Dev;

/// <summary>
/// Which parameters the inventory may plant a text canary into. A text written into a parameter that only takes a value
/// (a scale override, a formula, a unit) makes Revit raise an error nobody can dismiss, so the filter is conservative: a string parameter
/// that is not read-only, and, for a built-in one, whose name does not say it carries a value. The failures preprocessor of the planting
/// is the second guard; this filter keeps the common cases from reaching it.
/// </summary>
public static class PlantableParameters
{
    // Parts of a built-in parameter name that mark a value or a switch stored as text.
    private static readonly string[] ValueSemantics =
    [
        "SCALE", "OVERRIDE", "FORMULA", "UNIT", "GUID", "VERSION", "ANGLE", "ELEVATION", "OFFSET", "RATIO", "COLOR", "PATTERN", "FORMAT",
    ];

    /// <summary>Tells whether a text canary may be written, and why not when it may not.</summary>
    /// <param name="isString">The parameter stores a string.</param>
    /// <param name="isReadOnly">The parameter is read-only.</param>
    /// <param name="builtInName">Name of the built-in parameter, or null for a shared or project parameter.</param>
    /// <param name="reason">Why the parameter is excluded; null when it is plantable.</param>
    /// <returns>True when the parameter is plantable.</returns>
    public static bool IsPlantable(bool isString, bool isReadOnly, string? builtInName, out string? reason)
    {
        reason = null;
        if (!isString)
        {
            reason = "not a string parameter";
            return false;
        }

        if (isReadOnly)
        {
            reason = "read-only parameter";
            return false;
        }

        if (!string.IsNullOrEmpty(builtInName))
        {
            foreach (string marker in ValueSemantics)
            {
                if (builtInName!.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    reason = "built-in parameter with value semantics (" + marker + ")";
                    return false;
                }
            }
        }

        return true;
    }
}
