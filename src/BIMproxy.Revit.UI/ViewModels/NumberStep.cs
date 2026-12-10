// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>
/// Steps the whole number typed in a number field (arrow keys, page keys). No WPF type: unit tested without a window.
/// </summary>
public static class NumberStep
{
    /// <summary>Step of the Up and Down keys.</summary>
    public const int Small = 1;

    /// <summary>Step of the Page Up and Page Down keys.</summary>
    public const int Large = 10;

    /// <summary>
    /// Returns the text of the field after a step, or <c>null</c> when the text is not a whole number (the field is
    /// then left as typed, and the page shows its own validation message). The result never goes below zero.
    /// </summary>
    /// <param name="text">Current text of the field.</param>
    /// <param name="delta">Signed step.</param>
    public static string? Apply(string? text, int delta)
    {
        if (!int.TryParse((text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            return null;
        }

        long next = (long)value + delta;
        if (next < 0)
        {
            next = 0;
        }

        if (next > int.MaxValue)
        {
            next = int.MaxValue;
        }

        return next.ToString(CultureInfo.InvariantCulture);
    }
}
