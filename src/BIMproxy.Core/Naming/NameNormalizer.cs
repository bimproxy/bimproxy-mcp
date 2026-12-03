// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text;

namespace BIMproxy.Core.Naming;

/// <summary>
/// Case-, accent- and whitespace-insensitive text normalization and Levenshtein edit distance
/// for resolving localized Revit category and parameter names.
/// </summary>
public static class NameNormalizer
{
    /// <summary>
    /// Normalizes a name for language-independent lookup: trims and collapses whitespace,
    /// strips combining diacritics (Unicode FormD), expands common Latin ligatures (<c>œ</c>/<c>æ</c>),
    /// and folds to invariant uppercase.
    /// </summary>
    /// <param name="text">The raw name or identifier, or null.</param>
    /// <returns>The normalized string, or empty when <paramref name="text"/> is null or whitespace.</returns>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string decomposed = text!.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        bool pendingSpace = false;

        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (builder.Length > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            switch (c)
            {
                case 'œ':
                case 'Œ':
                    builder.Append("OE");
                    break;
                case 'æ':
                case 'Æ':
                    builder.Append("AE");
                    break;
                default:
                    builder.Append(char.ToUpperInvariant(c));
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>Computes the Levenshtein edit distance between two strings.</summary>
    /// <param name="left">First string.</param>
    /// <param name="right">Second string.</param>
    /// <returns>The minimum number of single-character insertions, deletions or substitutions.</returns>
    public static int EditDistance(string left, string right)
    {
        if (left is null)
        {
            throw new ArgumentNullException(nameof(left));
        }

        if (right is null)
        {
            throw new ArgumentNullException(nameof(right));
        }

        if (left.Length == 0)
        {
            return right.Length;
        }

        if (right.Length == 0)
        {
            return left.Length;
        }

        // Keep the shorter string across the columns to minimize row allocation.
        if (left.Length < right.Length)
        {
            (left, right) = (right, left);
        }

        int columns = right.Length;
        int[] previous = new int[columns + 1];
        int[] current = new int[columns + 1];

        for (int j = 0; j <= columns; j++)
        {
            previous[j] = j;
        }

        for (int i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            char leftChar = left[i - 1];

            for (int j = 1; j <= columns; j++)
            {
                int substitutionCost = leftChar == right[j - 1] ? 0 : 1;
                int deletion = previous[j] + 1;
                int insertion = current[j - 1] + 1;
                int substitution = previous[j - 1] + substitutionCost;
                current[j] = Math.Min(Math.Min(deletion, insertion), substitution);
            }

            (previous, current) = (current, previous);
        }

        return previous[columns];
    }
}
