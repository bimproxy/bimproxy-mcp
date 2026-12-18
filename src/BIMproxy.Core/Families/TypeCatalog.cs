// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;

namespace BIMproxy.Core.Families;

/// <summary>
/// Reads the type names of a Revit type catalog: the <c>.txt</c> file next to a family file, a header row of parameter
/// definitions, then one row per type whose first field is the type name.
/// </summary>
public static class TypeCatalog
{
    /// <summary>Extension of a type catalog file.</summary>
    public const string Extension = ".txt";

    /// <summary>Largest number of type names read from one catalog.</summary>
    public const int MaxTypes = 2000;

    /// <summary>Decodes the bytes of a catalog: UTF-8 or UTF-16 with a byte order mark, UTF-8, else Latin-1 (ANSI files).</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes is null)
        {
            throw new ArgumentNullException(nameof(bytes));
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding("iso-8859-1").GetString(bytes);
        }
    }

    /// <summary>Gets the type names of a catalog, in file order, without duplicates (case-insensitive).</summary>
    public static IReadOnlyList<string> ReadTypeNames(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool header = true;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0)
            {
                continue;
            }

            // The first row holds the parameter definitions.
            if (header)
            {
                header = false;
                continue;
            }

            string name = FirstField(line).Trim();
            if (name.Length > 0 && seen.Add(name))
            {
                names.Add(name);
                if (names.Count >= MaxTypes)
                {
                    break;
                }
            }
        }

        return names;
    }

    private static string FirstField(string line)
    {
        if (!line.StartsWith("\"", StringComparison.Ordinal))
        {
            int comma = line.IndexOf(',');
            return comma < 0 ? line : line.Substring(0, comma);
        }

        var field = new StringBuilder();
        for (int i = 1; i < line.Length; i++)
        {
            char c = line[i];
            if (c != '"')
            {
                _ = field.Append(c);
                continue;
            }

            if (i + 1 < line.Length && line[i + 1] == '"')
            {
                _ = field.Append('"');
                i++;
                continue;
            }

            break;
        }

        return field.ToString();
    }
}
