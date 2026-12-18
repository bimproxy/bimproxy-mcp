// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Documents;

/// <summary>Short names of Revit unit identifiers (specs, units, symbols), as the AI writes them.</summary>
public static class UnitKeys
{
    /// <summary>Key that stands for a unit with no symbol.</summary>
    public const string NoSymbol = "none";

    private static readonly Regex VersionSuffix = new(@"-\d+(\.\d+)*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Gives the short key of a type id such as <c>autodesk.unit.unit:millimeters-1.0.1</c>, here <c>millimeters</c>:
    /// what follows the colon, without the version. An empty id gives <see cref="NoSymbol"/>.
    /// </summary>
    public static string KeyOf(string? typeId)
    {
        if (string.IsNullOrWhiteSpace(typeId))
        {
            return NoSymbol;
        }

        string text = typeId!.Trim();
        int colon = text.LastIndexOf(':');
        if (colon >= 0 && colon < text.Length - 1)
        {
            text = text.Substring(colon + 1);
        }

        return VersionSuffix.Replace(text, string.Empty);
    }

    /// <summary>Gets whether a key written by the caller designates a type id (case-insensitive).</summary>
    public static bool Matches(string? key, string? typeId) =>
        !string.IsNullOrWhiteSpace(key) && string.Equals(key!.Trim(), KeyOf(typeId), StringComparison.OrdinalIgnoreCase);
}

/// <summary>The format of one measurable quantity, as kept to undo a change of the project units.</summary>
/// <param name="UnitTypeId">Full type id of the display unit</param>
/// <param name="SymbolTypeId">Full type id of the symbol, empty for none</param>
/// <param name="Accuracy">Rounding in the display unit</param>
/// <param name="SuppressTrailingZeros">Trailing zeros are hidden</param>
/// <param name="SuppressLeadingZeros">The zero before the decimal point is hidden</param>
/// <param name="UsePlusPrefix">A plus sign shows before positive values</param>
/// <param name="UseDigitGrouping">Digits are grouped</param>
/// <param name="SuppressSpaces">Spaces between the value and the unit are removed</param>
public sealed record UnitFormatState(
    string UnitTypeId,
    string SymbolTypeId,
    double Accuracy,
    bool SuppressTrailingZeros,
    bool SuppressLeadingZeros,
    bool UsePlusPrefix,
    bool UseDigitGrouping,
    bool SuppressSpaces)
{
    private const char Separator = ';';

    /// <summary>Writes the state as text: eight fields separated by <c>;</c>.</summary>
    public string Encode() =>
        string.Join(
            Separator.ToString(),
            UnitTypeId,
            SymbolTypeId,
            Accuracy.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            SuppressTrailingZeros ? "1" : "0",
            SuppressLeadingZeros ? "1" : "0",
            UsePlusPrefix ? "1" : "0",
            UseDigitGrouping ? "1" : "0",
            SuppressSpaces ? "1" : "0");

    /// <summary>Reads a state written by <see cref="Encode"/>; null when the text is not one.</summary>
    public static UnitFormatState? Decode(string? text)
    {
        string[] parts = (text ?? string.Empty).Split(Separator);
        if (parts.Length != 8
            || parts[0].Length == 0
            || !double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double accuracy))
        {
            return null;
        }

        return new UnitFormatState(parts[0], parts[1], accuracy, parts[3] == "1", parts[4] == "1", parts[5] == "1", parts[6] == "1", parts[7] == "1");
    }
}
