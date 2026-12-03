// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Server.Tools;

/// <summary>
/// Binds the pagination cursors returned to the AI to the call that produced them: the tool, the target document and the
/// other arguments (the filters). A cursor replayed on another tool, another document or with other filters is refused with
/// <c>invalid_arguments</c> instead of silently paging through the wrong set. The add-in keeps issuing its own opaque cursors;
/// the server wraps them in a short signed token (<c>c1.</c> + base64url of a 6-byte MAC and the inner cursor) and unwraps them
/// on the way back. The MAC key is random per server process: a cursor does not survive a server restart (start paging again).
/// </summary>
internal sealed class CursorBinder
{
    /// <summary>Prefix of the cursors handed to the AI.</summary>
    public const string Prefix = "c1.";

    private const int MacBytes = 6;
    private const string CursorArgument = "cursor";

    private static readonly Regex NextCursorPattern = new("\"nextCursor\"\\s*:\\s*\"([^\"\\\\]+)\"", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> UnboundArguments = new(StringComparer.Ordinal) { CursorArgument, "limit", "documentId" };

    private readonly byte[] _key;

    public CursorBinder()
        : this(RandomNumberGenerator.GetBytes(32))
    {
    }

    public CursorBinder(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _key = key;
    }

    /// <summary>Checks the <c>cursor</c> argument of a call and replaces it by the inner cursor of the add-in.</summary>
    /// <param name="tool">Name of the called tool.</param>
    /// <param name="arguments">Arguments as sent by the AI.</param>
    /// <param name="fallbackDocumentId">Document the call targets when <c>documentId</c> is absent (last active document seen), or null.</param>
    /// <param name="callId">Correlation id of the call.</param>
    /// <param name="unwrapped">The arguments to send to Revit.</param>
    /// <returns>An error to return to the AI, or null.</returns>
    public ToolError? TryUnbind(string tool, JsonElement arguments, string? fallbackDocumentId, string callId, out JsonElement unwrapped)
    {
        unwrapped = arguments;
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty(CursorArgument, out JsonElement cursorElement)
            || cursorElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string cursor = cursorElement.GetString() ?? string.Empty;
        if (!TryOpen(tool, arguments, fallbackDocumentId, cursor, out string? inner))
        {
            return new ToolError(
                ErrorCodes.InvalidArguments,
                "'cursor' does not belong to this call: it was issued for another tool, another document or other filters, or by a previous server run.",
                "Pass the exact 'nextCursor' of the previous page together with the same tool, 'documentId' and filters (only 'limit' may change), or omit 'cursor' to start again.",
                ErrorDetails.Technical(("tool", tool)),
                callId);
        }

        unwrapped = Replace(arguments, inner!);
        return null;
    }

    /// <summary>Wraps every <c>nextCursor</c> of a response into a cursor bound to the call.</summary>
    /// <param name="tool">Name of the called tool.</param>
    /// <param name="arguments">Arguments of the call as sent by the AI.</param>
    /// <param name="fallbackDocumentId">Document the call targets when <c>documentId</c> is absent, or null.</param>
    /// <param name="responseText">Text of the response envelope.</param>
    /// <returns>The response text with bound cursors, or the same text when it has none.</returns>
    public string BindResponse(string tool, JsonElement arguments, string? fallbackDocumentId, string responseText)
    {
        ArgumentNullException.ThrowIfNull(responseText);
        if (!responseText.Contains("\"nextCursor\"", StringComparison.Ordinal))
        {
            return responseText;
        }

        return NextCursorPattern.Replace(responseText, match =>
        {
            string inner = match.Groups[1].Value;
            return "\"nextCursor\":\"" + Seal(tool, arguments, fallbackDocumentId, inner) + "\"";
        });
    }

    internal string Seal(string tool, JsonElement arguments, string? fallbackDocumentId, string inner)
    {
        byte[] innerBytes = Encoding.UTF8.GetBytes(inner);
        byte[] mac = ComputeMac(tool, arguments, fallbackDocumentId, innerBytes);
        byte[] payload = new byte[MacBytes + innerBytes.Length];
        Buffer.BlockCopy(mac, 0, payload, 0, MacBytes);
        Buffer.BlockCopy(innerBytes, 0, payload, MacBytes, innerBytes.Length);
        return Prefix + Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string? ReadDocumentId(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("documentId", out JsonElement id)
        && id.ValueKind == JsonValueKind.String
        && !string.IsNullOrEmpty(id.GetString())
            ? id.GetString()
            : null;

    private static JsonElement WithoutUnbound(JsonElement arguments) =>
        JsonObjects.Without(arguments, static name => UnboundArguments.Contains(name));

    private static JsonElement Replace(JsonElement arguments, string inner) =>
        JsonObjects.WithString(arguments, CursorArgument, inner);

    private bool TryOpen(string tool, JsonElement arguments, string? fallbackDocumentId, string cursor, out string? inner)
    {
        inner = null;
        if (!cursor.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] payload;
        try
        {
            string base64 = cursor.Substring(Prefix.Length).Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            payload = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            // Malformed token: refused by the caller like any other foreign cursor.
            return false;
        }

        if (payload.Length <= MacBytes)
        {
            return false;
        }

        byte[] innerBytes = new byte[payload.Length - MacBytes];
        Buffer.BlockCopy(payload, MacBytes, innerBytes, 0, innerBytes.Length);
        byte[] expected = ComputeMac(tool, arguments, fallbackDocumentId, innerBytes);
        byte[] received = new byte[MacBytes];
        Buffer.BlockCopy(payload, 0, received, 0, MacBytes);
        if (!CryptographicOperations.FixedTimeEquals(expected, received))
        {
            return false;
        }

        inner = Encoding.UTF8.GetString(innerBytes);
        return true;
    }

    private byte[] ComputeMac(string tool, JsonElement arguments, string? fallbackDocumentId, byte[] innerBytes)
    {
        string documentId = ReadDocumentId(arguments) ?? fallbackDocumentId ?? string.Empty;
        string filters = CircuitBreaker.ComputeArgumentsHash(WithoutUnbound(arguments));
        using var hmac = new HMACSHA256(_key);
        byte[] head = Encoding.UTF8.GetBytes(tool + "\n" + documentId + "\n" + filters + "\n");
        byte[] data = new byte[head.Length + innerBytes.Length];
        Buffer.BlockCopy(head, 0, data, 0, head.Length);
        Buffer.BlockCopy(innerBytes, 0, data, head.Length, innerBytes.Length);
        byte[] full = hmac.ComputeHash(data);
        byte[] mac = new byte[MacBytes];
        Buffer.BlockCopy(full, 0, mac, 0, MacBytes);
        return mac;
    }
}
