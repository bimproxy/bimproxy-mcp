// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using BIMproxy.Contracts.Tools.Expert;

namespace BIMproxy.Core.Expert;

/// <summary>A script module the user approved: a script kept under a name (ADR 0037 section 4).</summary>
/// <param name="Name">3 to 40 characters: lower-case letters, digits and dashes</param>
/// <param name="Purpose">What the module does, as the AI wrote it and the user read it</param>
/// <param name="Mode"><c>read</c> or <c>write</c></param>
/// <param name="Code">The C# code the user approved (aliases, never real values)</param>
/// <param name="CodeSha256">SHA-256 of the code, lower-case hexadecimal</param>
/// <param name="SavedAtUtc">When the user approved it</param>
public sealed record ScriptModule(string Name, string Purpose, string Mode, string Code, string CodeSha256, DateTimeOffset SavedAtUtc);

/// <summary>Why a module file is not used.</summary>
public enum ScriptModuleProblem
{
    /// <summary>The file is fine.</summary>
    None,

    /// <summary>The file cannot be read as a module (damaged, too large, or a name that does not match).</summary>
    Unreadable,

    /// <summary>The signature does not verify: the file was changed without the key of this installation.</summary>
    Signature,

    /// <summary>The code does not match its recorded SHA-256.</summary>
    Hash,

    /// <summary>The module was deleted by the user and its file was put back (or the list of deleted modules does not verify): it needs a fresh save.</summary>
    Deleted,
}

/// <summary>An entry of the store: a verified module, or a file that is listed but never run.</summary>
/// <param name="Name">The name (the file name for an invalid entry, cut to 80 characters)</param>
/// <param name="Module">The verified module; null when the file is invalid</param>
/// <param name="Problem">What is wrong with the file; <see cref="ScriptModuleProblem.None"/> when valid</param>
public sealed record ScriptModuleEntry(string Name, ScriptModule? Module, ScriptModuleProblem Problem)
{
    /// <summary>Gets a value indicating whether the module verified.</summary>
    public bool IsValid => Module is not null;
}

/// <summary>What a save did.</summary>
public enum ScriptModuleSaveOutcome
{
    /// <summary>The module was stored.</summary>
    Saved,

    /// <summary>The same module (name, code, mode and purpose) was already stored: nothing was written.</summary>
    Unchanged,

    /// <summary>The name is taken by other code, another mode or purpose, or by a file that does not verify: delete it first.</summary>
    NameTaken,

    /// <summary>There are already 50 modules.</summary>
    TooMany,

    /// <summary>Name, purpose, mode or code does not respect the rules.</summary>
    Invalid,

    /// <summary>The module could not be signed or written (no key: expert mode was never turned on; or an I/O failure).</summary>
    Failed,
}

/// <summary>
/// The saved script modules (ADR 0037 section 4): one signed file per module in <c>modules</c>, beside the settings. The signature
/// is made with the key of the expert settings, so a file edited on disk, copied from another installation or renamed is listed as
/// invalid and never runs. Only the add-in writes the store: after the user approved a save (the handler), or when the user deletes
/// a module in the panel; the server only reads it.
/// </summary>
public sealed class ScriptModuleStore
{
    /// <summary>Folder of the store, next to the settings file.</summary>
    public const string FolderName = "modules";

    private const string Extension = ".json";
    private const string TombstoneFileName = "deleted.tombstones";
    private const string Format = "bimproxy-module-v1";
    private const int MaxPurposeLength = ExecuteCsharpTool.MaxPurposeLength;
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxListedFiles = 200;
    private const int MaxShownNameLength = 80;

    private static readonly object Gate = new();

    private readonly string _settingsPath;
    private readonly string _folder;
    private readonly Func<DateTimeOffset> _utcNow;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="settingsPath">Path of the settings file: the store and the key are beside it</param>
    /// <param name="utcNow">The clock; null for the system clock</param>
    public ScriptModuleStore(string settingsPath, Func<DateTimeOffset>? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            throw new ArgumentException("A settings path is required.", nameof(settingsPath));
        }

        _settingsPath = Path.GetFullPath(settingsPath);
        _folder = Path.Combine(Path.GetDirectoryName(_settingsPath) ?? string.Empty, FolderName);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Raised in this process after a module was stored or deleted.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets a value indicating whether a name respects the rules: 3 to 40 characters, a-z, 0-9 and dashes.</summary>
    public static bool IsValidName(string? name)
    {
        if (name is null || name.Length < ManageScriptModulesTool.MinNameLength || name.Length > ManageScriptModulesTool.MaxNameLength)
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!(c is >= 'a' and <= 'z' || c is >= '0' and <= '9' || c == '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Lists every module file, valid or not, by name.</summary>
    public IReadOnlyList<ScriptModuleEntry> List()
    {
        lock (Gate)
        {
            return ListUnlocked();
        }
    }

    /// <summary>Gets a verified module by name.</summary>
    /// <param name="name">The module name</param>
    /// <param name="module">The module when found and verified</param>
    /// <returns>None when found and valid; Unreadable when there is no such file (or it is not a module); else why it is refused</returns>
    public ScriptModuleProblem TryGet(string name, out ScriptModule? module)
    {
        module = null;
        if (!IsValidName(name))
        {
            return ScriptModuleProblem.Unreadable;
        }

        lock (Gate)
        {
            string path = PathOf(name);
            if (!File.Exists(path))
            {
                return ScriptModuleProblem.Unreadable;
            }

            ScriptModuleEntry entry = Read(path, ReadTombstones());
            module = entry.Module;
            return entry.Problem;
        }
    }

    /// <summary>Gets a value indicating whether a file exists under a name (valid or not).</summary>
    public bool Exists(string name) => IsValidName(name) && File.Exists(PathOf(name));

    /// <summary>
    /// Stores a module the user approved. The caller is the handler, after the click: this method trusts nothing else, and checks
    /// every rule again.
    /// </summary>
    public ScriptModuleSaveOutcome Save(string name, string purpose, string mode, string code)
    {
        if (!IsValidName(name)
            || mode is not ("read" or "write")
            || string.IsNullOrWhiteSpace(purpose)
            || purpose.Length > MaxPurposeLength
            || string.IsNullOrWhiteSpace(code)
            || Encoding.UTF8.GetByteCount(code) > ManageScriptModulesTool.MaxCodeBytes)
        {
            return ScriptModuleSaveOutcome.Invalid;
        }

        string trimmedPurpose = purpose.Trim();
        lock (Gate)
        {
            string path = PathOf(name);
            if (File.Exists(path))
            {
                ScriptModuleEntry existing = Read(path, ReadTombstones());
                return existing.Module is { } module
                    && string.Equals(module.Code, code, StringComparison.Ordinal)
                    && string.Equals(module.Mode, mode, StringComparison.Ordinal)
                    && string.Equals(module.Purpose, trimmedPurpose, StringComparison.Ordinal)
                        ? ScriptModuleSaveOutcome.Unchanged
                        : ScriptModuleSaveOutcome.NameTaken;
            }

            if (CountFiles() >= ManageScriptModulesTool.MaxModules)
            {
                return ScriptModuleSaveOutcome.TooMany;
            }

            // A fresh save, approved by the user, lifts the tombstone of this name. A list that does not verify can only be started
            // again when no module file is left that it could have been protecting.
            List<Tombstone>? tombstones = ReadTombstones();
            if (tombstones is null)
            {
                if (CountFiles() > 0)
                {
                    return ScriptModuleSaveOutcome.Failed;
                }

                tombstones = [];
                if (!WriteTombstones(tombstones))
                {
                    return ScriptModuleSaveOutcome.Failed;
                }
            }
            else if (tombstones.RemoveAll(t => string.Equals(t.Name, name, StringComparison.Ordinal)) > 0 && !WriteTombstones(tombstones))
            {
                return ScriptModuleSaveOutcome.Failed;
            }

            DateTimeOffset savedAt = _utcNow().ToUniversalTime();
            var created = new ScriptModule(name, trimmedPurpose, mode, code, ScriptSeal.CodeHash(code), savedAt);
            string? signature = ExpertSettingsSigner.SignRecord(_settingsPath, Canonical(created));
            if (signature is null || !TryWrite(path, created, signature))
            {
                return ScriptModuleSaveOutcome.Failed;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return ScriptModuleSaveOutcome.Saved;
    }

    /// <summary>
    /// Deletes a module file by name, valid or not. A file the store lists with a name that is not a valid module name (someone
    /// put it there) can be deleted too, as long as the name is a plain file name inside the folder.
    /// </summary>
    /// <returns>True when a file was deleted</returns>
    public bool Delete(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxShownNameLength || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Trim('.').Length == 0)
        {
            return false;
        }

        bool deleted;
        lock (Gate)
        {
            string path = PathOf(name);
            try
            {
                deleted = File.Exists(path);
                if (deleted)
                {
                    // A module that verified is remembered as deleted (name and code hash, signed): its file put back never verifies.
                    List<Tombstone>? tombstones = ReadTombstones();
                    ScriptModuleEntry entry = Read(path, tombstones);
                    if (entry.Module is { } removed)
                    {
                        tombstones ??= [];
                        tombstones.Add(new Tombstone(removed.Name, removed.CodeSha256));
                        if (!WriteTombstones(tombstones))
                        {
                            return false;
                        }
                    }

                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        if (deleted)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return deleted;
    }

    // Length-prefixed fields: a value cannot move between fields without changing the signature. The name is signed, so a file
    // renamed or copied under another name does not verify.
    private static string Canonical(ScriptModule module)
    {
        var builder = new StringBuilder(Format).Append(';');
        foreach (string field in new[]
        {
            module.Name,
            module.Purpose,
            module.Mode,
            module.CodeSha256,
            module.SavedAtUtc.ToString("O", CultureInfo.InvariantCulture),
        })
        {
            _ = builder.Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field).Append(';');
        }

        return builder.ToString();
    }

    // Tombstones: a deleted module whose file is put back must not verify again.

    private sealed record Tombstone(string Name, string CodeSha256);

    private string TombstonePath => Path.Combine(_folder, TombstoneFileName);

    private static string TombstoneCanonical(IReadOnlyList<Tombstone> list)
    {
        var builder = new StringBuilder("bimproxy-module-tombstones-v1;").Append(list.Count.ToString(CultureInfo.InvariantCulture)).Append(';');
        foreach (Tombstone item in list)
        {
            foreach (string field in new[] { item.Name, item.CodeSha256 })
            {
                _ = builder.Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field).Append(';');
            }
        }

        return builder.ToString();
    }

    // Null when the list exists but does not verify (edited, unreadable, signed by another key): nothing can be trusted then.
    private List<Tombstone>? ReadTombstones()
    {
        string path = TombstonePath;
        var list = new List<Tombstone>();
        if (!File.Exists(path))
        {
            return list;
        }

        try
        {
            if (new FileInfo(path).Length > MaxFileBytes * 4)
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("entries", out JsonElement entries)
                || entries.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || Text(entry, "name") is not { } name || Text(entry, "codeSha256") is not { } hash)
                {
                    return null;
                }

                list.Add(new Tombstone(name, hash));
            }

            return ExpertSettingsSigner.VerifyRecord(_settingsPath, TombstoneCanonical(list), Text(root, "signature")) ? list : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private bool WriteTombstones(IReadOnlyList<Tombstone> list)
    {
        string? signature = ExpertSettingsSigner.SignRecord(_settingsPath, TombstoneCanonical(list));
        if (signature is null)
        {
            return false;
        }

        string path = TombstonePath;
        string temporary = path + ".tmp";
        try
        {
            _ = Directory.CreateDirectory(_folder);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("format", "bimproxy-module-tombstones-v1");
                writer.WriteStartArray("entries");
                foreach (Tombstone item in list)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", item.Name);
                    writer.WriteString("codeSha256", item.CodeSha256);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteString("signature", signature);
                writer.WriteEndObject();
            }

            if (File.Exists(path))
            {
                File.Replace(temporary, path, null);
            }
            else
            {
                File.Move(temporary, path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string PathOf(string name) => Path.Combine(_folder, name + Extension);

    private int CountFiles() => Directory.Exists(_folder) ? Directory.EnumerateFiles(_folder, "*" + Extension).Count() : 0;

    private List<ScriptModuleEntry> ListUnlocked()
    {
        if (!Directory.Exists(_folder))
        {
            return [];
        }

        var entries = new List<ScriptModuleEntry>();
        List<Tombstone>? tombstones = ReadTombstones();
        try
        {
            foreach (string path in Directory.EnumerateFiles(_folder, "*" + Extension).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Take(MaxListedFiles))
            {
                entries.Add(Read(path, tombstones));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return entries;
        }

        return entries;
    }

    private ScriptModuleEntry Read(string path, IReadOnlyList<Tombstone>? tombstones)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        string shown = stem.Length <= MaxShownNameLength ? stem : stem.Substring(0, MaxShownNameLength);
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                return new ScriptModuleEntry(shown, null, ScriptModuleProblem.Unreadable);
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !string.Equals(Text(root, "format"), Format, StringComparison.Ordinal)
                || Text(root, "name") is not { } name
                || Text(root, "purpose") is not { } purpose
                || Text(root, "mode") is not { } mode
                || Text(root, "code") is not { } code
                || Text(root, "codeSha256") is not { } hash
                || Text(root, "savedAtUtc") is not { } savedText
                || Text(root, "signature") is not { } signature
                || !DateTimeOffset.TryParseExact(savedText, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset savedAt)
                || !string.Equals(name, stem, StringComparison.Ordinal)
                || !IsValidName(name)
                || mode is not ("read" or "write"))
            {
                return new ScriptModuleEntry(shown, null, ScriptModuleProblem.Unreadable);
            }

            var module = new ScriptModule(name, purpose, mode, code, hash, savedAt);
            if (!ExpertSettingsSigner.VerifyRecord(_settingsPath, Canonical(module), signature))
            {
                return new ScriptModuleEntry(shown, null, ScriptModuleProblem.Signature);
            }

            // The signature covers the recorded hash; the hash must also be that of the code that will run.
            if (!string.Equals(ScriptSeal.CodeHash(code), hash, StringComparison.OrdinalIgnoreCase)
                || Encoding.UTF8.GetByteCount(code) > ManageScriptModulesTool.MaxCodeBytes)
            {
                return new ScriptModuleEntry(shown, null, ScriptModuleProblem.Hash);
            }

            // A module the user deleted does not come back by putting its file back.
            if (tombstones is null || tombstones.Any(t => string.Equals(t.Name, name, StringComparison.Ordinal) && string.Equals(t.CodeSha256, hash, StringComparison.OrdinalIgnoreCase)))
            {
                return new ScriptModuleEntry(shown, null, ScriptModuleProblem.Deleted);
            }

            return new ScriptModuleEntry(name, module, ScriptModuleProblem.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return new ScriptModuleEntry(shown, null, ScriptModuleProblem.Unreadable);
        }
    }

    private static string? Text(JsonElement root, string property) =>
        root.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private bool TryWrite(string path, ScriptModule module, string signature)
    {
        string temporary = path + ".tmp";
        try
        {
            _ = Directory.CreateDirectory(_folder);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("format", Format);
                writer.WriteString("name", module.Name);
                writer.WriteString("purpose", module.Purpose);
                writer.WriteString("mode", module.Mode);
                writer.WriteString("code", module.Code);
                writer.WriteString("codeSha256", module.CodeSha256);
                writer.WriteString("savedAtUtc", module.SavedAtUtc.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteString("signature", signature);
                writer.WriteEndObject();
            }

            // Never over an existing file: the name is taken until the module is deleted.
            File.Move(temporary, path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The temporary file stays; it is not a module (no .json extension) and is replaced by the next save.
            }

            return false;
        }
    }
}
