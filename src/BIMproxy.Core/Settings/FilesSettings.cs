// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Settings;

/// <summary>One folder the user allowed BIMproxy tools to use (settings <c>files.allowedFolders</c>).</summary>
/// <param name="Alias">Short user name of the folder (letters, digits, '_' and '-'); the only thing the AI ever sees.</param>
/// <param name="Path">Absolute local or UNC path of the folder. Never sent to the AI.</param>
/// <param name="Write">Whether tools may write files there (exports); reading is always allowed.</param>
public sealed record AllowedFolder(string Alias, string Path, bool Write);

/// <summary>
/// The <c>files</c> section of the settings: the folders the user chose for family files and exports.
/// Tools can only touch files below these folders (see <see cref="AllowedFolders"/>).
/// </summary>
public sealed record FilesSettings
{
    /// <summary>Maximum length of an alias.</summary>
    public const int MaxAliasLength = 32;

    /// <summary>Maximum number of folders.</summary>
    public const int MaxFolders = 20;

    private FilesSettings(IReadOnlyList<AllowedFolder> folders)
    {
        Folders = folders;
    }

    /// <summary>Gets the settings with no allowed folder (the default).</summary>
    public static FilesSettings Empty { get; } = new(Array.Empty<AllowedFolder>());

    /// <summary>Gets the allowed folders, in the order chosen by the user.</summary>
    public IReadOnlyList<AllowedFolder> Folders { get; }

    /// <summary>Validates and creates the settings.</summary>
    /// <param name="folders">The folders.</param>
    /// <param name="settings">The created settings, or null when invalid.</param>
    /// <param name="error">A technical explanation when invalid, else null.</param>
    /// <returns>True when valid.</returns>
    public static bool TryCreate(IEnumerable<AllowedFolder> folders, out FilesSettings? settings, out string? error)
    {
        if (folders is null)
        {
            throw new ArgumentNullException(nameof(folders));
        }

        settings = null;
        var list = new List<AllowedFolder>();
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AllowedFolder folder in folders)
        {
            if (!IsValidAlias(folder.Alias))
            {
                error = "An alias must be 1 to " + MaxAliasLength + " letters, digits, '_' or '-'.";
                return false;
            }

            if (!IsAbsoluteLocalOrUnc(folder.Path))
            {
                error = "A folder path must be an absolute local path (C:\\...) or a UNC path (\\\\server\\share\\...).";
                return false;
            }

            if (folder.Write && IsProtectedLocation(folder.Path))
            {
                error = "A folder with 'Write' cannot be a drive root, the Windows, Program Files or ProgramData folders, or BIMproxy's own data folder.";
                return false;
            }

            if (!aliases.Add(folder.Alias))
            {
                error = "Two folders use the same alias.";
                return false;
            }

            list.Add(new AllowedFolder(folder.Alias, folder.Path.Trim(), folder.Write));
        }

        if (list.Count > MaxFolders)
        {
            error = "At most " + MaxFolders + " folders can be allowed.";
            return false;
        }

        settings = new FilesSettings(list);
        error = null;
        return true;
    }

    /// <summary>Folder names generic enough to become the default alias as they are (compared without case).</summary>
    private static readonly HashSet<string> GenericFolderNames = new(
        new[]
        {
            "exports", "export", "families", "familles", "family", "pdf", "dwg", "ifc", "images", "checkpoints",
            "sauvegardes", "models", "maquettes", "links", "liens", "documents", "BIMproxy",
        },
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Derives a valid alias from a folder path: its name with other characters replaced by '-', made unique with a numeric suffix.</summary>
    /// <param name="path">The folder path.</param>
    /// <param name="existing">Aliases already used (compared without case).</param>
    /// <returns>A valid alias that is not in <paramref name="existing"/>.</returns>
    public static string DeriveAlias(string? path, IEnumerable<string> existing)
    {
        if (existing is null)
        {
            throw new ArgumentNullException(nameof(existing));
        }

        string name = (path ?? string.Empty).Trim().TrimEnd('\\', '/');
        int cut = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
        name = cut >= 0 ? name.Substring(cut + 1) : name;
        var chars = new char[name.Length];
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            bool ok = (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9') || c is '_' or '-';
            chars[i] = ok ? c : '-';
        }

        // The name of a folder can be a client or a project name, and the alias reaches the AI: only a generic word is kept.
        string cleaned = new string(chars).Trim('-');
        string baseAlias = GenericFolderNames.Contains(cleaned) ? cleaned : "folder";

        var used = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        string candidate = baseAlias;
        for (int n = 2; used.Contains(candidate); n++)
        {
            candidate = baseAlias + n;
        }

        return candidate;
    }

    /// <summary>Gets whether <paramref name="alias"/> is a valid folder alias.</summary>
    /// <param name="alias">The alias.</param>
    /// <returns>True when 1 to 32 letters, digits, '_' or '-'.</returns>
    public static bool IsValidAlias(string? alias) =>
        !string.IsNullOrEmpty(alias)
        && alias!.Length <= MaxAliasLength
        && alias.All(c => (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9') || c is '_' or '-');

    /// <summary>Gets whether a folder is too sensitive to let tools write below it.</summary>
    /// <param name="path">Absolute path of the folder.</param>
    /// <returns>True for a drive root, the Windows, Program Files and ProgramData folders (and what is below them) and BIMproxy's own LocalAppData folder.</returns>
    public static bool IsProtectedLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string full;
        try
        {
            full = System.IO.Path.GetFullPath(path!.Trim()).TrimEnd(System.IO.Path.DirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException)
        {
            return false;
        }

        // A drive root ("C:") or a UNC share root has no parent folder.
        if (System.IO.Path.GetDirectoryName(full + System.IO.Path.DirectorySeparatorChar) is null)
        {
            return true;
        }

        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy"),
        ];
        foreach (string root in roots)
        {
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }

            string trimmed = System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            if (string.Equals(full, trimmed, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(trimmed + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Gets whether <paramref name="path"/> is an absolute local path with a drive letter, or a UNC path.</summary>
    /// <param name="path">The path text.</param>
    /// <returns>True for <c>C:\dir</c>, <c>C:/dir</c> and <c>\\server\share</c>; false for relative, rooted-without-drive and device paths.</returns>
    public static bool IsAbsoluteLocalOrUnc(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string text = path!.Trim();
        if (text.IndexOf('\0') >= 0 || text.StartsWith("\\\\?\\", StringComparison.Ordinal) || text.StartsWith("\\\\.\\", StringComparison.Ordinal))
        {
            return false;
        }

        bool drive = text.Length >= 3
            && ((text[0] is >= 'a' and <= 'z') || (text[0] is >= 'A' and <= 'Z'))
            && text[1] == ':'
            && (text[2] == '\\' || text[2] == '/');
        if (drive)
        {
            return true;
        }

        // UNC: \\server\share (at least a server and a share).
        if (text.StartsWith("\\\\", StringComparison.Ordinal))
        {
            string[] parts = text.Substring(2).Split('\\');
            return parts.Length >= 2 && parts[0].Length > 0 && parts[1].Length > 0;
        }

        return false;
    }
}

internal sealed record AllowedFolderFile(string? Alias, string? Path, bool? Write);

internal sealed record FilesFile(IReadOnlyList<AllowedFolderFile>? AllowedFolders);
