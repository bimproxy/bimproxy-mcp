// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Presentation;

/// <summary>
/// The languages of the BIMproxy panel. English is the default, whatever the language of Revit or Windows; only a
/// choice the user made in the panel (saved in <see cref="UiPreferences.Language"/>) changes it.
/// </summary>
public static class UiLanguage
{
    /// <summary>Code of English, the default language.</summary>
    public const string English = "en";

    /// <summary>Code of French.</summary>
    public const string French = "fr";

    private static readonly char[] RegionSeparators = ['-', '_'];

    /// <summary>Gets the codes of the languages the panel is translated into, in the order of the language menu.</summary>
    public static IReadOnlyList<string> Supported { get; } = new[] { English, French };

    /// <summary>Returns the supported code that <paramref name="code"/> stands for (case and region ignored); English when empty or unknown.</summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return English;
        }

        string trimmed = code!.Trim();
        int dash = trimmed.IndexOfAny(RegionSeparators);
        string primary = (dash > 0 ? trimmed.Substring(0, dash) : trimmed).ToLowerInvariant();
        return string.Equals(primary, French, StringComparison.Ordinal) ? French : English;
    }

    /// <summary>Gets the name of a language in that language ("English", "Français"), as the language menu lists it.</summary>
    public static string NativeName(string code) =>
        string.Equals(Normalize(code), French, StringComparison.Ordinal) ? "Français" : "English";
}
