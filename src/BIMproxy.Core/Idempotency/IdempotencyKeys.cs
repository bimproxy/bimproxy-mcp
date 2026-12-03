// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using BIMproxy.Core.Json;

namespace BIMproxy.Core.Idempotency;

/// <summary>
/// Idempotency keys of write calls.
/// When the AI gives no key, the server derives one from the tool, the canonical arguments and a short time window,
/// so an accidental immediate retry is not applied twice (docs/adr/0006-tool-contract-model.md).
/// </summary>
public static class IdempotencyKeys
{
    /// <summary>Maximum length of a key supplied by the AI.</summary>
    public const int MaxLength = 128;

    /// <summary>Validates a key supplied by the AI.</summary>
    /// <param name="key">The key.</param>
    /// <returns>True when the key is 1-128 printable ASCII characters.</returns>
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

    /// <summary>Derives a key from the call content, its scope and an epoch: the same tool, arguments, scope and epoch always give the same key.</summary>
    /// <param name="tool">Tool name.</param>
    /// <param name="canonicalArgumentsJson">Arguments serialized canonically (without the key itself; they include <c>modelVersion</c> when the caller gave it).</param>
    /// <param name="scope">The resolved document the call targets, or null when unknown: the same call on another document is another call.</param>
    /// <param name="epoch">Changes when the model is rolled back (undo): a call repeated after an undo is a new call.</param>
    /// <returns>A key prefixed with <c>auto:</c>.</returns>
    public static string DeriveStable(string tool, string canonicalArgumentsJson, string? scope = null, int epoch = 0)
    {
        string material = tool + "\n" + (scope ?? string.Empty) + "\n" + epoch.ToString(CultureInfo.InvariantCulture) + "\n" + canonicalArgumentsJson;
        return "auto:" + CanonicalJson.Sha256Hex(material).Substring(0, 32);
    }

    /// <summary>Derives a key from the call content and a time window.</summary>
    /// <param name="tool">Tool name.</param>
    /// <param name="canonicalArgumentsJson">Arguments serialized canonically (without the key itself).</param>
    /// <param name="now">Current time.</param>
    /// <param name="window">Width of the time window.</param>
    /// <returns>A key prefixed with <c>auto:</c>.</returns>
    public static string Derive(string tool, string canonicalArgumentsJson, DateTimeOffset now, TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window));
        }

        long bucket = now.UtcTicks / window.Ticks;
        string material = tool + "\n" + bucket.ToString(CultureInfo.InvariantCulture) + "\n" + canonicalArgumentsJson;
        return "auto:" + CanonicalJson.Sha256Hex(material).Substring(0, 32);
    }
}
