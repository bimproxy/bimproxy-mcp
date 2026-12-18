// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Settings;

/// <summary>A file below an allowed folder, as shown to the AI: the folder alias and a relative path, never a full path.</summary>
public sealed record AllowedPath(string Alias, string RelativePath);

/// <summary>Pure resolver of the folders the user allowed (<see cref="FilesSettings"/>).</summary>
public sealed class AllowedFolders
{
    private readonly FilesSettings _settings;

    /// <summary>Initializes a new instance.</summary>
    public AllowedFolders(FilesSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>Gets the aliases of all allowed folders.</summary>
    public IReadOnlyList<string> Aliases => _settings.Folders.Select(f => f.Alias).ToArray();

    /// <summary>Finds an allowed folder from the alias of a request: the single lookup of every handler.</summary>
    /// <param name="alias">Folder alias of the request.</param>
    /// <param name="egress">Egress filter of the call, or null to look the alias up as sent only.</param>
    /// <returns>The folder; use its own <see cref="AllowedFolder.Alias"/> to echo it, never the string of the request.</returns>
    public AllowedFolder Find(string? alias, EgressFilter? egress)
    {
        AllowedFolder? folder = ByAlias(alias);
        if (folder is null && egress is not null && !string.IsNullOrEmpty(alias))
        {
            string? rehydrated = null;
            try
            {
                rehydrated = AliasRehydrator.RehydrateText(alias!, egress);
            }
            catch (BimproxyException ex) when (ex.Code == ErrorCodes.UnknownAlias)
            {
                // Alias-shaped token never issued by this project: refused like any unknown alias.
                rehydrated = null;
            }

            if (rehydrated is not null && !string.Equals(rehydrated, alias, StringComparison.Ordinal))
            {
                folder = ByAlias(rehydrated);
            }
        }

        return folder ?? throw Refused(
            "This folder alias is not allowed.",
            _settings.Folders.Count == 0
                ? "No folder is allowed yet: the user adds folders in the BIMproxy settings (Folders), then you use their alias."
                : "Use one of the allowed aliases: " + string.Join(", ", Aliases) + ".");
    }

    /// <summary>Resolves an alias and a relative path to a full path below the allowed folder.</summary>
    /// <param name="alias">Folder alias of the request (case-insensitive).</param>
    /// <param name="relativePath">Relative path below the folder; null or empty for the folder itself.</param>
    /// <param name="requireWrite">True when the tool writes: the folder must allow writing.</param>
    /// <param name="egress">Egress filter of the call: lets the alias be recognized in the form the AI received it.</param>
    /// <returns>The full path.</returns>
    public string Resolve(string? alias, string? relativePath, bool requireWrite, EgressFilter? egress = null)
    {
        AllowedFolder folder = Find(alias, egress);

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
            return RefuseDataRoot(root);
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
        return RefuseDataRoot(full);
    }

    /// <summary>
    /// Resolves the folder and the relative path of a request that names an existing file, for a path the AI received
    /// as text.
    /// </summary>
    /// <param name="alias">Folder alias of the request.</param>
    /// <param name="relativePath">Relative path of the file, as sent.</param>
    /// <param name="egress">Egress filter of the call.</param>
    /// <returns>The full path; the one for the path as sent when neither form exists, so the caller reports its own error.</returns>
    public string ResolveFile(string? alias, string? relativePath, EgressFilter? egress)
    {
        string asSent = Resolve(alias, relativePath, requireWrite: false, egress);
        if (File.Exists(asSent) || egress is null || string.IsNullOrEmpty(relativePath))
        {
            return asSent;
        }

        string rehydrated;
        try
        {
            rehydrated = AliasRehydrator.RehydrateText(relativePath!, egress);
        }
        catch (BimproxyException ex) when (ex.Code == ErrorCodes.UnknownAlias)
        {
            return asSent;
        }

        if (string.Equals(rehydrated, relativePath, StringComparison.Ordinal))
        {
            return asSent;
        }

        string full = Resolve(alias, rehydrated, requireWrite: false, egress);
        return File.Exists(full) ? full : asSent;
    }

    /// <summary>Gives the alias and the relative path of a full path, for responses (never the full path).</summary>
    /// <param name="fullPath">A full path, normally returned by <see cref="Resolve"/> or listed below it</param>
    /// <returns>The alias and relative path</returns>
    public AllowedPath? ToRelative(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        string full = Path.GetFullPath(fullPath);

        // Longest root first, so a nested folder gets its own alias.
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
    /// Refuses a path when a folder or the file below the allowed root (the root itself is the user's choice) is a
    /// junction or a symbolic link: it could lead out of the allowed folder after the check.
    /// </summary>
    internal static void RefuseReparsePoints(string root, string full)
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
            FileAttributes attributes;
            try
            {
                // GetAttributes does not follow a link: a dangling link is seen, not taken as missing.
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Refused("The path cannot be checked.", "Use a folder and file name that the user can read.");
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw Refused(
                    "The path goes through a link or junction.",
                    "Use a real folder or file inside the allowed folder: links and junctions are refused because they can lead out of it.");
            }
        }
    }

    // A folder above BIMproxy's data folder (the user profile) must not give access to its modules, reports and settings.
    private static string RefuseDataRoot(string full) =>
        FilesSettings.IsInDataRoot(full)
            ? throw Refused("This path is inside BIMproxy's own data folder.", "Use a folder of your own below the allowed folder.")
            : full;

    private AllowedFolder? ByAlias(string? alias) =>
        _settings.Folders.FirstOrDefault(f => string.Equals(f.Alias, alias, StringComparison.OrdinalIgnoreCase));

    private static BimproxyException Refused(string message, string hint) =>
        new(ErrorCodes.FolderNotAllowed, message, hint);
}
