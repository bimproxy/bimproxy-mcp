// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Exports;

/// <summary>
/// Protects a CSV text that another program wrote (for example a Revit schedule export): every cell that a spreadsheet would run
/// as a formula gets an apostrophe in front, exactly as <see cref="CsvWriter"/> does for the files BIMproxy writes itself.
/// Plain numbers (<c>-12.5</c>, <c>+3</c>, <c>-4 m</c>) are left alone: they are not formulas and must stay numbers.
/// </summary>
public static class CsvFormulaGuard
{
    private static readonly Regex PlainNumber = new(
        @"^[+-]?\d[\d.,' ]*(\s?[%°A-Za-z²³/]{1,10})?$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    /// <summary>Protects the cells of a CSV text, keeping quoting, delimiters and line breaks as they are.</summary>
    /// <param name="csv">The CSV text (comma, semicolon or tab separated, quotes doubled).</param>
    /// <param name="delimiter">The field delimiter.</param>
    /// <returns>The same CSV with the dangerous cells guarded.</returns>
    public static string Neutralize(string csv, char delimiter)
    {
        if (csv is null)
        {
            throw new ArgumentNullException(nameof(csv));
        }

        var output = new StringBuilder(csv.Length + 16);
        int i = 0;
        while (i < csv.Length)
        {
            i = ReadField(csv, i, delimiter, output);
            if (i >= csv.Length)
            {
                break;
            }

            char separator = csv[i++];
            output.Append(separator);
            if (separator == '\r' && i < csv.Length && csv[i] == '\n')
            {
                output.Append('\n');
                i++;
            }
        }

        return output.ToString();
    }

    private static int ReadField(string csv, int start, char delimiter, StringBuilder output)
    {
        int i = start;
        var value = new StringBuilder();
        var trailing = new StringBuilder();
        bool quoted = i < csv.Length && csv[i] == '"';
        if (quoted)
        {
            i++;
            while (i < csv.Length)
            {
                if (csv[i] == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"')
                    {
                        value.Append('"');
                        i += 2;
                        continue;
                    }

                    i++;
                    break;
                }

                value.Append(csv[i++]);
            }

            // Anything between the closing quote and the end of the field is kept as it is.
            while (i < csv.Length && csv[i] != delimiter && csv[i] != '\r' && csv[i] != '\n')
            {
                trailing.Append(csv[i++]);
            }
        }
        else
        {
            while (i < csv.Length && csv[i] != delimiter && csv[i] != '\r' && csv[i] != '\n')
            {
                value.Append(csv[i++]);
            }
        }

        string text = value.ToString();
        string guarded = text.Length > 0 && !PlainNumber.IsMatch(text) ? CsvWriter.AddFormulaGuard(text) : text;
        if (quoted)
        {
            output.Append('"').Append(guarded.Replace("\"", "\"\"")).Append('"').Append(trailing);
        }
        else
        {
            output.Append(guarded);
        }

        return i;
    }
}
