// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Security.Cryptography;
using System.Text;

namespace BIMproxy.Transport.Security;

/// <summary>Generation and constant-time comparison of session tokens and pipe names.</summary>
public static class SessionTokens
{
    /// <summary>Generates a 256-bit token, base64url without padding.</summary>
    /// <returns>The token.</returns>
    public static string GenerateToken() => ToBase64Url(RandomBytes(32));

    /// <summary>Generates a unique pipe name for a host process. The random part prevents collisions and guessing.</summary>
    /// <param name="processId">Host process id.</param>
    /// <returns>The pipe name.</returns>
    public static string GeneratePipeName(int processId)
    {
        byte[] random = RandomBytes(12);
        var builder = new StringBuilder("BIMproxy-");
        builder.Append(processId.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('-');
        foreach (byte b in random)
        {
            builder.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>Compares two tokens in constant time with respect to their content.</summary>
    /// <param name="expected">The expected token.</param>
    /// <param name="actual">The presented token.</param>
    /// <returns>True when equal.</returns>
    public static bool FixedTimeEquals(string expected, string? actual)
    {
        if (expected is null)
        {
            throw new ArgumentNullException(nameof(expected));
        }

        if (actual is null)
        {
            return false;
        }

        byte[] left = Encoding.UTF8.GetBytes(expected);
        byte[] right = Encoding.UTF8.GetBytes(actual);
        int difference = left.Length ^ right.Length;
        for (int i = 0; i < left.Length; i++)
        {
            difference |= left[i] ^ (i < right.Length ? right[i] : 0);
        }

        return difference == 0;
    }

    private static byte[] RandomBytes(int count)
    {
        byte[] bytes = new byte[count];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(bytes);
        }

        return bytes;
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
