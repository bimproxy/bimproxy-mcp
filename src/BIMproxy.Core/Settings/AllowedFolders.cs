// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Settings;

/// <summary>A file below an allowed folder, as shown to the AI: the folder alias and a relative path, never a full path.</summary>
/// <param name="Alias">Alias of the allowed folder.</param>
/// <param name="RelativePath">Path below the folder, with '/' separators (empty for the folder itself).</param>
public sealed record AllowedPath(string Alias, string RelativePath);

/// <summary>
/// Pure resolver of the folders the user allowed (<see cref="FilesSettings"/>). A tool gives an alias and a relative
/// path; it gets a full path that is guaranteed to stay below the folder. Full paths never leave BIMproxy.
/// </summary>
public sealed class AllowedFolders
{
    private readonly FilesSettings _settings;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="settings">The files settings.</param>
    public AllowedFolders(FilesSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>Gets the aliases of all allowed folders.</summary>
    public IReadOnlyList<string> Aliases => _settings.Folders.Select(f => f.Alias).ToArray();

    /// <summary>Resolves an alias and a relative path to a full path below the allowed folder.</summary>
    /// <param name="alias">Folder alias chosen by the user in settings (case-insensitive).</param>
    /// <param name="relativePath">Relative path below the folder; null or empty for the folder itself.</param>
    /// <param name="requireWrite">True when the tool writes: the folder must allow writing.</param>
    /// <returns>The full path.</returns>
    /// <exception cref="BimproxyException"><see cref="ErrorCodes.FolderNotAllowed"/> when the alias is unknown, the folder is read-only, or the path is not relative and inside the folder.</exception>
    public string Resolve(string? alias, string? relativePath, bool requireWrite)
    {
        AllowedFolder folder = _settings.Folders.FirstOrDefault(f => string.Equals(f.Alias, alias, StringComparison.OrdinalIgnoreCase))
            ?? throw Refused(
                "This folder alias is not allowed.",
                _settings.Folders.Count == 0
                    ? "No folder is allowed yet: the user adds folders in the BIMproxy settings (Folders), then you use their alias."
                    : "Use one of the allowed aliases: " + string.Join(", ", Aliases) + ".");

        if (requireWrite && !folder.Write)
        {
            throw Refused(
                "This folder is read-only for BIMproxy.",
                "Ask the user to tick 'Write' for this folder in the BIMproxy settings, or use another folder.");
        }

        string root = Path.GetFullPath(folder.Path);
        string relative = (relativePath ?? string.Empty).Trim();
        if (relative.Length == 0)
        {
            return root;
        }

        if (relative.StartsWith("/", StringComparison.Ordinal)
            || relative.StartsWith("\\", StringComparison.Ordinal)
            || relative.IndexOf(':') >= 0)
        {
            throw Refused("The path must be relative to the folder.", "Pass a path below the folder alias, such as 'Doors/door.rfa': no drive and no leading slash.");
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (string segment in relative.Split('/', '\\'))
        {
            if (segment.IndexOfAny(invalid) >= 0)
            {
                throw Refused("The path contains characters that file names cannot have.", "Remove the characters < > \" | ? * from the path.");
            }
        }

        string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            throw Refused("The path leaves the allowed folder.", "Use a path inside the folder, without '..' that goes above it.");
        }

        RefuseReparsePoints(root, full);
        return full;
    }

    /// <summary>Gives the alias and the relative path of a full path, for responses (never the full path).</summary>
    /// <param name="fullPath">A full path, normally returned by <see cref="Resolve"/> or listed below it.</param>
    /// <returns>The alias and relative path, or null when the path is below no allowed folder.</returns>
    public AllowedPath? ToRelative(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        string full = Path.GetFullPath(fullPath);

        // Longest root first, so that a folder nested in another one gets its own alias.
        foreach (AllowedFolder folder in _settings.Folders.OrderByDescending(f => f.Path.Length))
        {
            string root = Path.GetFullPath(folder.Path).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return new AllowedPath(folder.Alias, string.Empty);
            }

            string prefix = root + Path.DirectorySeparatorChar;
            if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return new AllowedPath(folder.Alias, full.Substring(prefix.Length).Replace(Path.DirectorySeparatorChar, '/'));
            }
        }

        return null;
    }

    /// <summary>
    /// Refuses a path when a folder or the file below the allowed root (the root itself is the user's choice) is a junction or
    /// a symbolic link: it could lead out of the allowed folder after the check. Segments that do not exist yet are fine.
    /// </summary>
    private static void RefuseReparsePoints(string root, string full)
    {
        string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar);
        if (full.Length <= trimmedRoot.Length)
        {
            return;
        }

        string current = trimmedRoot;
        foreach (string segment in full.Substring(trimmedRoot.Length + 1).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            try
            {
                if (!Directory.Exists(current) && !File.Exists(current))
                {
                    return;
                }

                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw Refused(
                        "The path goes through a link or junction.",
                        "Use a real folder or file inside the allowed folder: links and junctions are refused because they can lead out of it.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Refused("The path cannot be checked.", "Use a folder and file name that the user can read.");
            }
        }
    }

    private static BimproxyException Refused(string message, string hint) =>
        new(ErrorCodes.FolderNotAllowed, message, hint);
}
