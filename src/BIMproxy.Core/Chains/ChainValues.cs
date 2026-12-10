// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Chains;

/// <summary>Comparison rules for the JSON values a chain handles: keys for joins, groups and de-duplication, masks, numbers.</summary>
internal static class ChainValues
{
    private static readonly Regex MaskPattern = new(
        @"^\[MASKED:[A-Za-z]+:(?<length>[0-9]+)\]$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Canonical key of a scalar: numbers by value (<c>1</c>, <c>1.0</c> and <c>1e0</c> share a key), strings ordinal,
    /// booleans. Null for an object, an array, a null or a masked string (which cannot be compared).
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The key, or null.</returns>
    public static string? KeyOf(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (value.TryGetDecimal(out decimal number))
                {
                    return "n:" + (number / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);
                }

                return "d:" + value.GetDouble().ToString("R", CultureInfo.InvariantCulture);

            case JsonValueKind.String:
                string text = value.GetString() ?? string.Empty;
                return IsMasked(text) ? null : "s:" + text;

            case JsonValueKind.True:
                return "b:true";

            case JsonValueKind.False:
                return "b:false";

            default:
                return null;
        }
    }

    /// <summary>Whether a string is a mask written by the egress filter (<c>[MASKED:FreeText:12]</c>).</summary>
    /// <param name="text">The string.</param>
    /// <returns>True for a mask.</returns>
    public static bool IsMasked(string text) =>
        text.StartsWith("[MASKED:", StringComparison.Ordinal) && MaskPattern.IsMatch(text);

    /// <summary>Whether a value is a mask of an empty text (<c>[MASKED:FreeText:0]</c>).</summary>
    /// <param name="value">The value.</param>
    /// <returns>True for a mask of length zero.</returns>
    public static bool IsMaskOfEmpty(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        Match match = MaskPattern.Match(value.GetString() ?? string.Empty);
        return match.Success && string.Equals(match.Groups["length"].Value, "0", StringComparison.Ordinal);
    }

    /// <summary>Whether a value is a masked string.</summary>
    /// <param name="value">The value.</param>
    /// <returns>True for a mask.</returns>
    public static bool IsMasked(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && IsMasked(value.GetString() ?? string.Empty);

    /// <summary>Reads a JSON number exactly as a decimal when it fits, else as a double.</summary>
    /// <param name="value">A JSON number.</param>
    /// <returns>The number.</returns>
    public static ChainNumber NumberOf(JsonElement value) =>
        value.TryGetDecimal(out decimal exact) ? new ChainNumber(exact) : new ChainNumber(value.GetDouble());
}

/// <summary>
/// A number of a chain: exact (decimal) when the JSON text fits a decimal, so that tolerance boundaries and sums of
/// lengths are exact; a double otherwise.
/// </summary>
internal readonly struct ChainNumber
{
    /// <summary>Initializes an exact number.</summary>
    /// <param name="exact">The value.</param>
    public ChainNumber(decimal exact)
    {
        Exact = exact;
        Approximate = (double)exact;
        IsExact = true;
    }

    /// <summary>Initializes an approximate number.</summary>
    /// <param name="approximate">The value.</param>
    public ChainNumber(double approximate)
    {
        Exact = 0m;
        Approximate = approximate;
        IsExact = false;
    }

    /// <summary>Gets the exact value, when <see cref="IsExact"/>.</summary>
    public decimal Exact { get; }

    /// <summary>Gets the value as a double.</summary>
    public double Approximate { get; }

    /// <summary>Gets a value indicating whether <see cref="Exact"/> holds the value.</summary>
    public bool IsExact { get; }

    /// <summary>Compares two numbers (exactly when both are exact).</summary>
    /// <param name="other">The other number.</param>
    /// <returns>Negative, zero or positive.</returns>
    public int CompareTo(ChainNumber other) =>
        IsExact && other.IsExact ? Exact.CompareTo(other.Exact) : Approximate.CompareTo(other.Approximate);
}
