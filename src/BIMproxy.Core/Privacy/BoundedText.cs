// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Privacy;

/// <summary>Bounds the length of a text that the egress filter has not seen yet (the message of a Revit exception).</summary>
public static class BoundedText
{
    /// <summary>
    /// Cuts <paramref name="text"/> to at most <paramref name="maxLength"/> characters without ever keeping part of a
    /// word.
    /// </summary>
    /// <param name="text">The text; null is read as empty.</param>
    /// <param name="maxLength">The maximum length, one or more.</param>
    /// <returns>The text unchanged when it fits, else its complete leading words.</returns>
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

        // value[end] is the first char after the kept text: words are complete only if it is a separator.
        int end = maxLength;
        while (end > 0 && !char.IsWhiteSpace(value[end]))
        {
            end--;
        }

        return value.Substring(0, end).TrimEnd();
    }
}
