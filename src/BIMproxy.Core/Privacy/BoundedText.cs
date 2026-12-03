// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Bounds the length of a text that the egress filter has not seen yet (the message of a Revit exception). Cutting in the middle of a word could leave
/// the first half of a project name or of an alias that the filter would no longer recognize, so the cut is made at a word boundary and the partial
/// last word is dropped.
/// </summary>
public static class BoundedText
{
    /// <summary>Cuts <paramref name="text"/> to at most <paramref name="maxLength"/> characters without ever keeping part of a word.</summary>
    /// <param name="text">The text; null is read as empty.</param>
    /// <param name="maxLength">The maximum length, one or more.</param>
    /// <returns>The text unchanged when it fits, else its complete leading words (possibly empty when the first word alone is too long).</returns>
    public static string CutAtWordBoundary(string? text, int maxLength)
    {
        if (maxLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength));
        }

        string value = text ?? string.Empty;
        if (value.Length <= maxLength)
        {
            return value;
        }

        // value[end] is the first character after the kept text: the kept words are complete only when it is a separator.
        int end = maxLength;
        while (end > 0 && !char.IsWhiteSpace(value[end]))
        {
            end--;
        }

        return value.Substring(0, end).TrimEnd();
    }
}
