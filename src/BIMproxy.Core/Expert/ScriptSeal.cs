// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BIMproxy.Core.Expert;

/// <summary>Proves to the add-in that the server compiled and checked exactly the code it is asked to run.</summary>
public static class ScriptSeal
{
    /// <summary>Computes the seal. <paramref name="inputJson"/> is the JSON text handed to the script, or null for none.</summary>
    public static string Compute(string sessionToken, string code, byte[] assembly, string mode, bool allowFilesAndNetwork, bool allowPrograms, string? inputJson = null, string? moduleName = null)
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
        byte[] inputHash = Sha256(Encoding.UTF8.GetBytes(inputJson ?? string.Empty));
        string header = string.Format(
            CultureInfo.InvariantCulture,
            "bimproxy-script-v2|{0}|{1}|{2}|{3}|",
            mode ?? string.Empty,
            allowFilesAndNetwork ? 1 : 0,
            allowPrograms ? 1 : 0,
            inputJson is null ? 0 : 1);
        if (moduleName is not null)
        {
            // A script loaded from a module is sealed with its name: the add-in checks the name against its own store.
            header += "module=" + moduleName.Length.ToString(CultureInfo.InvariantCulture) + ":" + moduleName + "|";
        }

        byte[] prefix = Encoding.UTF8.GetBytes(header);
        byte[] data = new byte[prefix.Length + codeHash.Length + assemblyHash.Length + inputHash.Length];
        Buffer.BlockCopy(prefix, 0, data, 0, prefix.Length);
        Buffer.BlockCopy(codeHash, 0, data, prefix.Length, codeHash.Length);
        Buffer.BlockCopy(assemblyHash, 0, data, prefix.Length + codeHash.Length, assemblyHash.Length);
        Buffer.BlockCopy(inputHash, 0, data, prefix.Length + codeHash.Length + assemblyHash.Length, inputHash.Length);
        return ToHex(hmac.ComputeHash(data));
    }

    /// <summary>Checks a seal in constant time.</summary>
    public static bool Verify(string sessionToken, string code, byte[] assembly, string mode, bool allowFilesAndNetwork, bool allowPrograms, string? seal, string? inputJson = null, string? moduleName = null)
    {
        if (string.IsNullOrEmpty(seal) || string.IsNullOrEmpty(sessionToken))
        {
            return false;
        }

        string expected = Compute(sessionToken, code, assembly, mode, allowFilesAndNetwork, allowPrograms, inputJson, moduleName);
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

    /// <summary>Computes the seal of a module to save: it proves the server compiled and checked exactly this code, name, purpose and mode.</summary>
    public static string ComputeModule(string sessionToken, string name, string purpose, string mode, string code, bool allowFilesAndNetwork, bool allowPrograms)
    {
        if (string.IsNullOrEmpty(sessionToken))
        {
            throw new ArgumentException("A session token is required.", nameof(sessionToken));
        }

        var text = new StringBuilder("bimproxy-module-save-v1;");
        foreach (string field in new[] { name ?? string.Empty, purpose ?? string.Empty, mode ?? string.Empty, allowFilesAndNetwork ? "1" : "0", allowPrograms ? "1" : "0", CodeHash(code ?? string.Empty) })
        {
            _ = text.Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field).Append(';');
        }

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(sessionToken));
        return ToHex(hmac.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Checks the seal of a module to save, in constant time.</summary>
    public static bool VerifyModule(string sessionToken, string name, string purpose, string mode, string code, bool allowFilesAndNetwork, bool allowPrograms, string? seal)
    {
        if (string.IsNullOrEmpty(seal) || string.IsNullOrEmpty(sessionToken))
        {
            return false;
        }

        string expected = ComputeModule(sessionToken, name, purpose, mode, code, allowFilesAndNetwork, allowPrograms);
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
    public static string CodeHash(string code)
    {
        if (code is null)
        {
            throw new ArgumentNullException(nameof(code));
        }

        return ToHex(Sha256(Encoding.UTF8.GetBytes(code)));
    }

    /// <summary>
    /// Gets the hash the user's approval is bound to: the code alone, or the code and its input together, so that an approved
    /// pair cannot be replayed with another input.
    /// </summary>
    public static string ApprovalHash(string code, string? inputJson) =>
        inputJson is null ? CodeHash(code) : ToHex(Sha256(Encoding.UTF8.GetBytes(CodeHash(code) + "|" + CodeHash(inputJson))));

    /// <summary>Gets the hash a save approval is bound to: the code, the name and the mode, so a grant cannot save anything else.</summary>
    public static string ModuleSaveApprovalHash(string code, string name, string mode) =>
        ApprovalHash(code, "module-save|" + name + "|" + mode);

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
