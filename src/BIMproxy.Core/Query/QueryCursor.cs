// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Query;

/// <summary>Keyset page window for <c>query_elements</c>: optional last scanned 64-bit ElementId and page size.</summary>
/// <param name="AfterId">Exclusive lower bound on 64-bit ElementId; null for the first page</param>
/// <param name="Limit">Maximum number of matching items to return on this page</param>
public readonly record struct QueryPageWindow(long? AfterId, int Limit);

/// <summary>
/// Validates paging arguments and encodes/decodes opaque keyset cursors (<c>q1:&lt;lastScannedElementId&gt;</c>) for
/// <c>query_elements</c>.
/// </summary>
public static class QueryCursor
{
    private const string Prefix = "q1:";

    /// <summary>Validates <c>limit</c> and <c>cursor</c> on a paged request.</summary>
    public static QueryPageWindow GetWindow(PagedDocumentRequest request, BimproxyLimits limits)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (limits is null)
        {
            throw new ArgumentNullException(nameof(limits));
        }

        int size = request.Limit ?? limits.DefaultPageSize;
        if (size < 1 || size > limits.MaxPageSize)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'limit' must be between 1 and {0}.", limits.MaxPageSize),
                "Use a smaller limit and follow 'nextCursor' to get the next pages.");
        }

        long? afterId = request.Cursor is null ? null : Decode(request.Cursor);
        return new QueryPageWindow(afterId, size);
    }

    /// <summary>Encodes the last scanned 64-bit ElementId into an opaque base64url cursor.</summary>
    public static string Encode(long lastScannedElementId)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Prefix + lastScannedElementId.ToString(CultureInfo.InvariantCulture));
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Decodes an opaque keyset cursor back into its last scanned 64-bit ElementId.</summary>
    public static long Decode(string cursor)
    {
        if (!string.IsNullOrEmpty(cursor))
        {
            try
            {
                string base64 = cursor.Replace('-', '+').Replace('_', '/');
                base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
                string text = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
                if (text.StartsWith(Prefix, StringComparison.Ordinal)
                    && long.TryParse(
                        text.Substring(Prefix.Length),
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture,
                        out long lastId))
                {
                    return lastId;
                }
            }
            catch (FormatException)
            {
                // Falls through to the structured error: a malformed cursor is invalid input.
            }
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'cursor' is not a valid query cursor.",
            "Pass the exact 'nextCursor' value returned by the previous 'query_elements' page, or omit 'cursor' to start from the beginning.");
    }
}
