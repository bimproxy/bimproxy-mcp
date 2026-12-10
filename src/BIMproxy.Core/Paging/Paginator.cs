// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Paging;

/// <summary>Applies the mandatory pagination of list tools.</summary>
public sealed class Paginator
{
    private const string CursorPrefix = "o1:";
    private readonly BimproxyLimits _limits;

    /// <summary>Initializes a new instance.</summary>
    public Paginator(BimproxyLimits limits)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
    }

    /// <summary>Validates the paging arguments of a request.</summary>
    public PageWindow GetWindow(PagedDocumentRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        int size = request.Limit ?? _limits.DefaultPageSize;
        if (size < 1 || size > _limits.MaxPageSize)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'limit' must be between 1 and {0}.", _limits.MaxPageSize),
                "Use a smaller limit and follow 'nextCursor' to get the next pages.");
        }

        int offset = request.Cursor is null ? 0 : DecodeCursor(request.Cursor);
        return new PageWindow(offset, size);
    }

    /// <summary>Builds the page of an ordered list.</summary>
    public static Page<TItem> Paginate<TSource, TItem>(IReadOnlyList<TSource> ordered, PageWindow window, Func<TSource, TItem> project)
    {
        if (ordered is null)
        {
            throw new ArgumentNullException(nameof(ordered));
        }

        if (project is null)
        {
            throw new ArgumentNullException(nameof(project));
        }

        int total = ordered.Count;
        int start = Math.Min(window.Offset, total);
        int end = Math.Min(start + window.Size, total);
        var items = new List<TItem>(end - start);
        for (int i = start; i < end; i++)
        {
            items.Add(project(ordered[i]));
        }

        string? next = end < total ? EncodeCursor(end) : null;
        return new Page<TItem>(items, total, next);
    }

    internal static string EncodeCursor(int offset)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(CursorPrefix + offset.ToString(CultureInfo.InvariantCulture));
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static int DecodeCursor(string cursor)
    {
        try
        {
            string base64 = cursor.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            string text = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            if (text.StartsWith(CursorPrefix, StringComparison.Ordinal)
                && int.TryParse(text.Substring(CursorPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int offset))
            {
                return offset;
            }
        }
        catch (FormatException)
        {
            // Falls through to the structured error: an invalid cursor is a user error.
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'cursor' is not a valid cursor.",
            "Pass the exact 'nextCursor' value of the previous page, or omit 'cursor' to start again.");
    }
}

/// <summary>Offset and size of a page.</summary>
/// <param name="Offset">Index of the first item</param>
/// <param name="Size">Maximum number of items</param>
public readonly record struct PageWindow(int Offset, int Size);
