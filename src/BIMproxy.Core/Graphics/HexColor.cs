// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Graphics;

/// <summary>An RGB colour parsed from '#RRGGBB'.</summary>
/// <param name="Red">Red, 0 to 255.</param>
/// <param name="Green">Green, 0 to 255.</param>
/// <param name="Blue">Blue, 0 to 255.</param>
public readonly record struct HexColor(byte Red, byte Green, byte Blue)
{
    /// <summary>Parses '#RRGGBB' (the '#' is optional, case-insensitive).</summary>
    /// <param name="text">Text to parse.</param>
    /// <param name="parameterName">Argument name used in the error message.</param>
    /// <returns>The colour.</returns>
    public static HexColor Parse(string text, string parameterName)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.StartsWith("#", System.StringComparison.Ordinal))
        {
            trimmed = trimmed.Substring(1);
        }

        if (trimmed.Length != 6 || !int.TryParse(trimmed, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int value))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' is not a colour '#RRGGBB'.",
                "Pass a colour such as '#FF0000' (red) or '#808080' (grey).");
        }

        return new HexColor((byte)((value >> 16) & 0xFF), (byte)((value >> 8) & 0xFF), (byte)(value & 0xFF));
    }

    /// <summary>Formats the colour as '#RRGGBB'.</summary>
    /// <returns>The text.</returns>
    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", Red, Green, Blue);
}
