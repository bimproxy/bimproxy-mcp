// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Case-, accent- and presentation-insensitive normalization used to find sensitive terms ("Société Générale" matches
/// "SOCIETE GENERALE"). Folds: accents (combining marks dropped), compatibility forms (full-width letters, ligatures,
/// superscripts: NFKD), no-break and other Unicode spaces to a plain space, invisible formatting characters
/// (zero-width space/joiners, soft hyphen, bidi marks) dropped, dash variants to '-', apostrophe variants to '\'',
/// and letters that do not decompose (ł ø ß æ œ đ ð þ ı) to their ASCII transliteration.
/// Keeps a map from normalized positions back to the original text.
/// </summary>
internal static class TextNormalizer
{
    public static string Normalize(string text) => Normalize(text, out _);

    /// <summary>Normalizes a text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="sourceIndex">For each normalized character, the index of the original character it comes from.</param>
    /// <returns>The normalized text.</returns>
    public static string Normalize(string text, out List<int> sourceIndex)
    {
        char[] chars = Normalize(text, out int[] map, out int length);
        sourceIndex = new List<int>(length);
        for (int i = 0; i < length; i++)
        {
            sourceIndex.Add(map[i]);
        }

        return new string(chars, 0, length);
    }

    /// <summary>Normalizes a text into arrays (fast path for large texts).</summary>
    /// <param name="text">The text.</param>
    /// <param name="sourceIndex">
    /// For each normalized character, the index of the original character it comes from (the high surrogate for a
    /// supplementary character).
    /// </param>
    /// <param name="length">Number of normalized characters (the arrays may be longer).</param>
    /// <returns>The normalized characters.</returns>
    public static char[] Normalize(string text, out int[] sourceIndex, out int length)
    {
        var chars = new char[text.Length];
        sourceIndex = new int[text.Length];
        int n = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char current = text[i];
            if (current < 0x80)
            {
                if (n == chars.Length)
                {
                    Grow(ref chars, ref sourceIndex);
                }

                chars[n] = current is >= 'a' and <= 'z' ? (char)(current - 32) : current;
                sourceIndex[n++] = i;
                continue;
            }

            string expanded = Expand(text, i, out int consumed);
            foreach (char c in expanded)
            {
                if (n == chars.Length)
                {
                    Grow(ref chars, ref sourceIndex);
                }

                chars[n] = c;
                sourceIndex[n++] = i;
            }

            i += consumed - 1;
        }

        length = n;
        return chars;
    }

    /// <summary>True for characters dropped by the normalization (combining accents).</summary>
    /// <param name="c">The character.</param>
    /// <returns>Whether the character is a non-spacing mark.</returns>
    public static bool IsCombiningMark(char c) =>
        c >= 0x80 && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;

    private static void Grow(ref char[] chars, ref int[] sourceIndex)
    {
        int size = Math.Max(16, chars.Length * 2);
        Array.Resize(ref chars, size);
        Array.Resize(ref sourceIndex, size);
    }

    // Normalized form of the non-ASCII code point starting at index; consumed = 1 or 2 UTF-16 units.
    private static string Expand(string text, int index, out int consumed)
    {
        char first = text[index];
        consumed = 1;
        string part;
        if (char.IsHighSurrogate(first) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
        {
            consumed = 2;
            part = text.Substring(index, 2);
        }
        else if (char.IsSurrogate(first))
        {
            return first.ToString(); // lone surrogate: kept as is (cannot be normalized)
        }
        else
        {
            if (TryMapSimple(first, out string? simple))
            {
                return simple;
            }

            part = first.ToString();
        }

        string decomposed = part.Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (c < 0x80)
            {
                _ = builder.Append(c is >= 'a' and <= 'z' ? (char)(c - 32) : c);
            }
            else if (TryMapSimple(c, out string? simple))
            {
                _ = builder.Append(simple);
            }
            else if (!IsCombiningMark(c))
            {
                _ = builder.Append(char.ToUpperInvariant(c));
            }
        }

        return builder.ToString();
    }

    // Foldings that are not (or not reliably) done by Unicode decomposition.
    private static bool TryMapSimple(char c, out string simple)
    {
        switch (c)
        {
            case 'ł' or 'Ł': simple = "L"; return true;
            case 'ø' or 'Ø': simple = "O"; return true;
            case 'ß' or 'ẞ': simple = "SS"; return true;
            case 'æ' or 'Æ': simple = "AE"; return true;
            case 'œ' or 'Œ': simple = "OE"; return true;
            case 'đ' or 'Đ' or 'ð' or 'Ð': simple = "D"; return true;
            case 'þ' or 'Þ': simple = "TH"; return true;
            case 'ı': simple = "I"; return true;
            case >= '‐' and <= '―' or '−' or '﹘' or '﹣' or '－': simple = "-"; return true;
            case '‘' or '’' or '‚' or '‛' or '′' or 'ʼ' or 'ʹ' or '´' or '＇': simple = "'"; return true;
        }

        UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(c);
        if (category == UnicodeCategory.SpaceSeparator)
        {
            simple = " ";
            return true;
        }

        if (category == UnicodeCategory.Format)
        {
            simple = string.Empty;
            return true;
        }

        simple = string.Empty;
        return false;
    }
}
