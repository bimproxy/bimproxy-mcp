// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BIMproxy.Core.Expert;

/// <summary>
/// Signs the <c>expert</c> section of <c>settings.json</c> (ADR 0027 §1): HMAC-SHA256 with a random key stored next to the settings, protected with
/// DPAPI for the current Windows user. A section that is not signed by this installation (edited by hand, by a script, copied from elsewhere) is
/// not trusted: at load it becomes Off with every sub-option off. The signature carries a monotonic counter (<c>counter.hmac</c>, the counter is signed too; a key with no readable counter is rotated at the next signature)
/// and the counter of the last signature is kept in a DPAPI-protected file next to the key: an older signed section copied back later (a replay of a
/// previous, more permissive choice) carries a lower counter and is refused. It stops edits of the file by anything that cannot use the key of the user; it
/// cannot stop code running as the same user with file access (documented: "Start programs" is full trust).
/// </summary>
public static class ExpertSettingsSigner
{
    /// <summary>Name of the key file, next to the settings file.</summary>
    public const string KeyFileName = "expert.key";

    /// <summary>Name of the file that holds the counter of the last signature, next to the key.</summary>
    public const string CounterFileName = "expert.counter";

    private static readonly object CounterGate = new();

    /// <summary>Signs settings, creating the key when there is none. Signing the same settings again returns the same counter; any other settings take the next one.</summary>
    /// <param name="settingsPath">Path of the settings file; the key lives in the same folder.</param>
    /// <param name="expert">The settings to sign.</param>
    /// <returns>The signature (<c>counter.hmac</c>, lower-case hexadecimal); null when the key or the counter cannot be written.</returns>
    public static string? Sign(string settingsPath, ExpertSettings expert)
    {
        string keyPath = KeyPathOf(settingsPath);
        bool keyExisted = File.Exists(keyPath);
        byte[]? key = GetKey(keyPath, create: true);
        if (key is null)
        {
            return null;
        }

        lock (CounterGate)
        {
            string content = Hmac(key, Canonical(expert));

            // A key that exists with no readable counter (a key from before the counter existed, a deleted or damaged counter file) cannot be trusted to
            // say what was signed before. It is rotated: a new key and a counter starting at 0 (so the first signature is 1) replace both files, and every
            // signature made with the old key fails to verify, so nothing can be replayed. The user simply turns expert mode on again.
            CounterState? read = ReadCounter(keyPath);
            if (read is null && keyExisted)
            {
                byte[]? rotated = RotateKey(keyPath);
                if (rotated is null)
                {
                    return null;
                }

                key = rotated;
                content = Hmac(key, Canonical(expert));
                read = new CounterState(0, string.Empty);
            }

            CounterState state = read ?? new CounterState(0, string.Empty);
            long counter = state.Counter;
            if (counter == 0 || !string.Equals(state.Content, content, StringComparison.Ordinal))
            {
                counter++;
                if (!WriteCounter(keyPath, new CounterState(counter, content)))
                {
                    return null;
                }
            }

            return counter.ToString(CultureInfo.InvariantCulture) + "." + Hmac(key, Canonical(expert) + "counter=" + counter.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Advances the counter with the default (all off) content, so that a more permissive section signed earlier and copied back later is refused.
    /// Called when expert mode is turned off. Does nothing when there is no key yet (nothing was ever signed).
    /// </summary>
    /// <param name="settingsPath">Path of the settings file.</param>
    /// <returns>True when nothing needed to be done or the counter is now past every earlier signature.</returns>
    public static bool Revoke(string settingsPath) =>
        !File.Exists(KeyPathOf(settingsPath)) || Sign(settingsPath, ExpertSettings.Default) is not null;

    /// <summary>Verifies the signature of settings.</summary>
    /// <param name="settingsPath">Path of the settings file.</param>
    /// <param name="expert">The settings read.</param>
    /// <param name="signature">The signature read, or null.</param>
    /// <returns>True when the signature was made by this installation for exactly these settings and is not older than the last one made.</returns>
    public static bool Verify(string settingsPath, ExpertSettings expert, string? signature)
    {
        if (string.IsNullOrEmpty(signature))
        {
            return false;
        }

        int dot = signature!.IndexOf('.');
        if (dot <= 0 || !long.TryParse(signature.Substring(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out long counter) || counter < 1)
        {
            return false;
        }

        string keyPath = KeyPathOf(settingsPath);
        byte[]? key = GetKey(keyPath, create: false);
        if (key is null)
        {
            return false;
        }

        string expected = Hmac(key, Canonical(expert) + "counter=" + counter.ToString(CultureInfo.InvariantCulture));
        string actual = signature.Substring(dot + 1);
        if (expected.Length != actual.Length)
        {
            return false;
        }

        int difference = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            difference |= expected[i] ^ char.ToLowerInvariant(actual[i]);
        }

        if (difference != 0)
        {
            return false;
        }

        // Anti-replay: a section whose counter is lower than the last one signed is an old choice put back.
        // A counter that cannot be read means the history is lost: nothing is trusted.
        lock (CounterGate)
        {
            CounterState? last = ReadCounter(keyPath);
            return last is not null && counter >= last.Counter;
        }
    }

    private static string KeyPathOf(string settingsPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath)) ?? string.Empty, KeyFileName);

    // Length-prefixed fields: no value can be moved from one field to another without changing the signature.
    private static string Canonical(ExpertSettings expert)
    {
        var builder = new StringBuilder("bimproxy-expert-v2;");
        void Field(string value) => builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';');
        Field(((int)expert.Mode).ToString(CultureInfo.InvariantCulture));
        Field(expert.AllowFilesAndNetwork ? "1" : "0");
        Field(expert.AllowPrograms ? "1" : "0");
        Field(((int)expert.DialogAnswers).ToString(CultureInfo.InvariantCulture));
        Field(expert.DialogRules.Count.ToString(CultureInfo.InvariantCulture));
        foreach (DialogRule rule in expert.DialogRules)
        {
            Field(rule.Pattern);
            Field(rule.Button);
        }

        return builder.ToString();
    }

    private static string Hmac(byte[] key, string text)
    {
        using var hmac = new HMACSHA256(key);
        byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(text));
        var builder = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
        {
            _ = builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private sealed record CounterState(long Counter, string Content);

    private static string CounterPathOf(string keyPath) =>
        Path.Combine(Path.GetDirectoryName(keyPath) ?? string.Empty, CounterFileName);

    // The counter file is DPAPI-protected like the key and holds "counter;content-tag". Missing, unreadable or malformed returns null (the caller decides).
    private static CounterState? ReadCounter(string keyPath)
    {
        string path = CounterPathOf(keyPath);
        try
        {
            if (File.Exists(path))
            {
                string text = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
                int separator = text.IndexOf(';');
                if (separator > 0 && long.TryParse(text.Substring(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out long counter))
                {
                    return new CounterState(counter, text.Substring(separator + 1));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }

        return null;
    }

    private static bool WriteCounter(string keyPath, CounterState state)
    {
        try
        {
            string text = state.Counter.ToString(CultureInfo.InvariantCulture) + ";" + state.Content;
            WriteReplacing(CounterPathOf(keyPath), ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return false;
        }
    }

    // Replaces the key and the counter file with a new random key and no counter; each file is written to a temporary file and moved over the old one.
    private static byte[]? RotateKey(string keyPath)
    {
        try
        {
            var key = new byte[32];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(key);
            }

            string counterPath = CounterPathOf(keyPath);
            if (File.Exists(counterPath))
            {
                File.Delete(counterPath);
            }

            WriteReplacing(keyPath, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
            return key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    private static void WriteReplacing(string path, byte[] bytes)
    {
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        if (File.Exists(path))
        {
            File.Replace(temporary, path, null);
        }
        else
        {
            File.Move(temporary, path);
        }
    }

    private static byte[]? GetKey(string keyPath, bool create)
    {
        try
        {
            if (File.Exists(keyPath))
            {
                return ProtectedData.Unprotect(File.ReadAllBytes(keyPath), null, DataProtectionScope.CurrentUser);
            }

            if (!create)
            {
                return null;
            }

            string? directory = Path.GetDirectoryName(keyPath);
            if (!string.IsNullOrEmpty(directory))
            {
                _ = Directory.CreateDirectory(directory!);
            }

            var key = new byte[32];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(key);
            }

            File.WriteAllBytes(keyPath, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
            return key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }
}
