// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text;

namespace BIMproxy.Core.Exports;

/// <summary>Pure helpers that make safe file names for exports.</summary>
public static class ExportNaming
{
    /// <summary>Maximum length of a file name written by an export, without extension.</summary>
    public const int MaxLength = 100;

    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>
    /// Makes a name usable as a file name: invalid characters become '_', runs of spaces collapse, leading and
    /// trailing dots and spaces are removed, device names (CON, NUL...) get a prefix, and the length is limited.
    /// </summary>
    public static string Sanitize(string? name, string fallback)
    {
        string cleaned = Clean(name);
        if (cleaned.Length == 0)
        {
            cleaned = Clean(fallback);
        }

        if (cleaned.Length == 0)
        {
            cleaned = "export";
        }

        return cleaned;
    }

    /// <summary>Removes the extension the user typed when it is the one of the format.</summary>
    public static string? StripExtension(string? name, string extension)
    {
        if (name is not null && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && name.Length > extension.Length)
        {
            return name.Substring(0, name.Length - extension.Length);
        }

        return name;
    }

    private static string Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name!.Length);
        foreach (char c in name)
        {
            bool bad = c < ' ' || Array.IndexOf(invalid, c) >= 0;
            builder.Append(bad ? '_' : c);
        }

        string text = builder.ToString();
        while (text.Contains("  "))
        {
            text = text.Replace("  ", " ");
        }

        text = text.Trim(' ', '.');
        if (text.Length > MaxLength)
        {
            text = text.Substring(0, MaxLength).TrimEnd(' ', '.');
        }

        string stem = text.Split('.')[0].Trim();
        if (ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            text = "_" + text;
        }

        return text;
    }
}
