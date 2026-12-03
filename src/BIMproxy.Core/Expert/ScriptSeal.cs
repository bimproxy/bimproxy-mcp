// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BIMproxy.Core.Expert;

/// <summary>
/// Proves to the add-in that the server compiled and checked exactly the code it is asked to run (ADR 0027 §2). The seal is an
/// HMAC-SHA256 over the source, the assembly, the mode and the permissions, keyed with the session token that only the server
/// and the add-in know. An AI that forges the arguments of <c>execute_batch</c> or any other call cannot produce it, so the code
/// shown in the approval dialog is always the code that runs.
/// </summary>
public static class ScriptSeal
{
    /// <summary>Computes the seal.</summary>
    /// <param name="sessionToken">Session token of the IPC pipe.</param>
    /// <param name="code">The C# source.</param>
    /// <param name="assembly">The compiled assembly bytes.</param>
    /// <param name="mode"><c>read</c> or <c>write</c>.</param>
    /// <param name="allowFilesAndNetwork">Permission the static checks ran with.</param>
    /// <param name="allowPrograms">Permission the static checks ran with.</param>
    /// <returns>The seal, lower-case hexadecimal.</returns>
    public static string Compute(string sessionToken, string code, byte[] assembly, string mode, bool allowFilesAndNetwork, bool allowPrograms)
    {
        if (string.IsNullOrEmpty(sessionToken))
        {
            throw new ArgumentException("A session token is required.", nameof(sessionToken));
        }

        if (code is null)
        {
            throw new ArgumentNullException(nameof(code));
        }

        if (assembly is null)
        {
            throw new ArgumentNullException(nameof(assembly));
        }

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(sessionToken));
        byte[] codeHash = Sha256(Encoding.UTF8.GetBytes(code));
        byte[] assemblyHash = Sha256(assembly);
        string header = string.Format(
            CultureInfo.InvariantCulture,
            "bimproxy-script-v1|{0}|{1}|{2}|",
            mode ?? string.Empty,
            allowFilesAndNetwork ? 1 : 0,
            allowPrograms ? 1 : 0);
        byte[] prefix = Encoding.UTF8.GetBytes(header);
        byte[] data = new byte[prefix.Length + codeHash.Length + assemblyHash.Length];
        Buffer.BlockCopy(prefix, 0, data, 0, prefix.Length);
        Buffer.BlockCopy(codeHash, 0, data, prefix.Length, codeHash.Length);
        Buffer.BlockCopy(assemblyHash, 0, data, prefix.Length + codeHash.Length, assemblyHash.Length);
        return ToHex(hmac.ComputeHash(data));
    }

    /// <summary>Checks a seal in constant time.</summary>
    /// <param name="sessionToken">Session token of the IPC pipe.</param>
    /// <param name="code">The C# source.</param>
    /// <param name="assembly">The compiled assembly bytes.</param>
    /// <param name="mode"><c>read</c> or <c>write</c>.</param>
    /// <param name="allowFilesAndNetwork">Permission the static checks ran with.</param>
    /// <param name="allowPrograms">Permission the static checks ran with.</param>
    /// <param name="seal">The seal to check.</param>
    /// <returns>True when the seal is valid.</returns>
    public static bool Verify(string sessionToken, string code, byte[] assembly, string mode, bool allowFilesAndNetwork, bool allowPrograms, string? seal)
    {
        if (string.IsNullOrEmpty(seal) || string.IsNullOrEmpty(sessionToken))
        {
            return false;
        }

        string expected = Compute(sessionToken, code, assembly, mode, allowFilesAndNetwork, allowPrograms);
        if (expected.Length != seal!.Length)
        {
            return false;
        }

        int difference = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            difference |= expected[i] ^ char.ToLowerInvariant(seal[i]);
        }

        return difference == 0;
    }

    /// <summary>Gets the SHA-256 of a code, lower-case hexadecimal: the user's approval of a script is bound to it.</summary>
    /// <param name="code">The sealed C# source.</param>
    /// <returns>The hash.</returns>
    public static string CodeHash(string code)
    {
        if (code is null)
        {
            throw new ArgumentNullException(nameof(code));
        }

        return ToHex(Sha256(Encoding.UTF8.GetBytes(code)));
    }

    private static byte[] Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
    }

    private static string ToHex(byte[] bytes)
    {
        var builder = new StringBuilder(bytes.Length * 2);
        foreach (byte b in bytes)
        {
            _ = builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}
