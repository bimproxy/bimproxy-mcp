// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Documents;

/// <summary>
/// Natural order of names: runs of digits compare by value, so <c>2</c> comes before <c>10</c>; where a run of
/// text meets a run of digits the text comes first (<c>A, B, 1, 2, 10</c>). Text compares ignoring case.
/// </summary>
public sealed class NaturalNameComparer : IComparer<string>
{
    /// <summary>Gets the shared instance.</summary>
    public static NaturalNameComparer Instance { get; } = new();

    /// <inheritdoc />
    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        int i = 0;
        int j = 0;
        while (i < x.Length && j < y.Length)
        {
            bool xDigit = IsDigit(x[i]);
            bool yDigit = IsDigit(y[j]);
            if (xDigit != yDigit)
            {
                return xDigit ? 1 : -1;
            }

            int iEnd = RunEnd(x, i, xDigit);
            int jEnd = RunEnd(y, j, yDigit);
            int result = xDigit
                ? CompareNumbers(x.Substring(i, iEnd - i), y.Substring(j, jEnd - j))
                : string.Compare(x.Substring(i, iEnd - i), y.Substring(j, jEnd - j), StringComparison.OrdinalIgnoreCase);
            if (result != 0)
            {
                return result;
            }

            i = iEnd;
            j = jEnd;
        }

        return (x.Length - i).CompareTo(y.Length - j);
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static int RunEnd(string text, int start, bool digits)
    {
        int end = start;
        while (end < text.Length && IsDigit(text[end]) == digits)
        {
            end++;
        }

        return end;
    }

    private static int CompareNumbers(string a, string b)
    {
        a = a.TrimStart('0');
        b = b.TrimStart('0');
        if (a.Length != b.Length)
        {
            return a.Length.CompareTo(b.Length);
        }

        return string.CompareOrdinal(a, b);
    }
}
