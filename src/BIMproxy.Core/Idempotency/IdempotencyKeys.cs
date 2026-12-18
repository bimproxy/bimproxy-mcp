// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using BIMproxy.Core.Json;

namespace BIMproxy.Core.Idempotency;

/// <summary>Idempotency keys of write calls.</summary>
public static class IdempotencyKeys
{
    /// <summary>Maximum length of a key supplied by the AI.</summary>
    public const int MaxLength = 128;

    /// <summary>Validates a key supplied by the AI.</summary>
    public static bool IsValid(string? key)
    {
        if (string.IsNullOrEmpty(key) || key!.Length > MaxLength)
        {
            return false;
        }

        foreach (char c in key)
        {
            if (c < 0x21 || c > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Derives a key from the call content: same tool, arguments, scope and epoch give the same key.</summary>
    /// <param name="tool">Tool name.</param>
    /// <param name="canonicalArgumentsJson">Canonical arguments without the key (with <c>modelVersion</c> when given).</param>
    /// <param name="scope">Resolved target document, or null when unknown.</param>
    /// <param name="epoch">Changes on undo: a call repeated after an undo is a new call.</param>
    /// <returns>A key prefixed with <c>auto:</c>.</returns>
    public static string DeriveStable(string tool, string canonicalArgumentsJson, string? scope = null, int epoch = 0)
    {
        string material = tool + "\n" + (scope ?? string.Empty) + "\n" + epoch.ToString(CultureInfo.InvariantCulture) + "\n" + canonicalArgumentsJson;
        return "auto:" + CanonicalJson.Sha256Hex(material).Substring(0, 32);
    }
}
