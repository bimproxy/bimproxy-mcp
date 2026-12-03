// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BIMproxy.Core.Json;

/// <summary>
/// The one canonical JSON form and SHA-256 hex digest used to compare and hash tool arguments
/// (circuit breaker, idempotency, plan hashes): object properties sorted by ordinal name, no whitespace.
/// </summary>
public static class CanonicalJson
{
    /// <summary>Writes a JSON element in canonical form.</summary>
    /// <param name="element">The element.</param>
    /// <param name="rootExclusions">Property names left out of the root object (not of nested objects).</param>
    /// <returns>Canonical JSON text.</returns>
    public static string Canonicalize(JsonElement element, params string[] rootExclusions)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, element, isRoot: true, rootExclusions ?? []);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Computes the lowercase hex SHA-256 digest of a text (UTF-8).</summary>
    /// <param name="text">The text.</param>
    /// <returns>64 hexadecimal characters.</returns>
    public static string Sha256Hex(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        using var sha = SHA256.Create();
        return ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)), 32);
    }

    /// <summary>Formats the first bytes of a digest as lowercase hex.</summary>
    /// <param name="hash">The digest.</param>
    /// <param name="byteCount">Number of leading bytes to format.</param>
    /// <returns>Lowercase hexadecimal text.</returns>
    public static string ToHex(byte[] hash, int byteCount)
    {
        if (hash is null)
        {
            throw new ArgumentNullException(nameof(hash));
        }

        var builder = new StringBuilder(byteCount * 2);
        for (int i = 0; i < byteCount; i++)
        {
            _ = builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element, bool isRoot, string[] rootExclusions)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
                {
                    if (isRoot && Array.IndexOf(rootExclusions, property.Name) >= 0)
                    {
                        continue;
                    }

                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value, isRoot: false, rootExclusions);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Write(writer, item, isRoot: false, rootExclusions);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}
