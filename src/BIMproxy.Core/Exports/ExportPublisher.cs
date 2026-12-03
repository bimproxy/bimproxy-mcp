// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Exports;

/// <summary>A file an export put in its final place.</summary>
/// <param name="FullPath">Full path (never sent to the AI).</param>
/// <param name="SizeBytes">Size in bytes.</param>
public sealed record PublishedFile(string FullPath, long SizeBytes);

/// <summary>
/// Gets exports into the folder the user allowed without ever overwriting by surprise. Revit writes into a staging
/// folder inside the target folder (so a move stays on the same volume); once the export is over, the files are
/// moved to their final place, or the whole call is refused when a name is taken and the user did not confirm.
/// </summary>
public static class ExportPublisher
{
    private const string StagingPrefix = ".bimproxy-export-";
    private const string AsidePrefix = ".bimproxy-aside-";

    /// <summary>Key of the detail of a conflict error that holds the number of files that already exist.</summary>
    public const string ExistingCountKey = "existingCount";

    private const int MaxListedConflicts = 10;

    /// <summary>Creates the target folder when missing, and an empty staging folder inside it.</summary>
    /// <param name="targetDirectory">Full path of the target folder.</param>
    /// <returns>Full path of the staging folder.</returns>
    /// <exception cref="BimproxyException"><see cref="ErrorCodes.RevitFailure"/> when the folder cannot be created or written.</exception>
    public static string CreateStaging(string targetDirectory)
    {
        try
        {
            _ = Directory.CreateDirectory(targetDirectory);
            string staging = Path.Combine(targetDirectory, StagingPrefix + Guid.NewGuid().ToString("N"));
            _ = Directory.CreateDirectory(staging);
            return staging;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw FileFailure(ex);
        }
    }

    /// <summary>Checks that none of the wanted files exists, before an export that would be wasted.</summary>
    /// <param name="targetDirectory">Target folder.</param>
    /// <param name="fileNames">Names of the files the export will write.</param>
    /// <param name="overwrite">True when the user confirmed overwriting.</param>
    /// <exception cref="BimproxyException"><see cref="ErrorCodes.ConfirmationRequired"/> when a file exists and overwriting was not confirmed.</exception>
    public static void EnsureFree(string targetDirectory, IEnumerable<string> fileNames, bool overwrite)
    {
        if (overwrite)
        {
            return;
        }

        IReadOnlyList<string> existing = FindExisting(targetDirectory, fileNames);
        if (existing.Count > 0)
        {
            throw Conflict(existing);
        }
    }

    /// <summary>Moves the staged files to the target folder.</summary>
    /// <param name="stagingDirectory">Staging folder from <see cref="CreateStaging"/>.</param>
    /// <param name="targetDirectory">Target folder.</param>
    /// <param name="overwrite">True when the user confirmed overwriting.</param>
    /// <param name="overwrote">True when at least one file was replaced.</param>
    /// <returns>The files in their final place.</returns>
    /// <exception cref="BimproxyException">
    /// <see cref="ErrorCodes.ConfirmationRequired"/> when a file exists and overwriting was not confirmed (nothing is moved);
    /// <see cref="ErrorCodes.RevitFailure"/> when the export wrote no file.
    /// </exception>
    public static IReadOnlyList<PublishedFile> Publish(string stagingDirectory, string targetDirectory, bool overwrite, out bool overwrote)
    {
        string root = Path.GetFullPath(stagingDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var moves = new List<(string From, string To)>();
        foreach (string file in Directory.EnumerateFiles(stagingDirectory, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string relative = Path.GetFullPath(file).Substring(root.Length);
            moves.Add((file, Path.Combine(targetDirectory, relative)));
        }

        if (moves.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit wrote no file.",
                "Check the views (printable, not empty) and the options, then try again with fewer views.");
        }

        List<string> existing = moves.Where(m => File.Exists(m.To)).Select(m => Path.GetFileName(m.To)).ToList();
        if (existing.Count > 0 && !overwrite)
        {
            throw Conflict(existing);
        }

        overwrote = existing.Count > 0;

        // Not atomic by nature, but never lossy: existing targets are first moved aside (same folder, hidden temporary
        // names), then the new files move in, then the asides go away. On any failure the new files are removed and the
        // asides are put back.
        var asides = new List<(string Original, string Aside)>();
        var placed = new List<string>();
        try
        {
            foreach ((string _, string to) in moves)
            {
                _ = Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (File.Exists(to))
                {
                    string aside = Path.Combine(Path.GetDirectoryName(to)!, AsidePrefix + Guid.NewGuid().ToString("N") + ".tmp");
                    File.Move(to, aside);
                    asides.Add((to, aside));
                    File.SetAttributes(aside, File.GetAttributes(aside) | FileAttributes.Hidden);
                }
            }

            foreach ((string from, string to) in moves)
            {
                File.Move(from, to);
                placed.Add(to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Restore(asides, placed);
            throw FileFailure(ex);
        }

        foreach ((string _, string aside) in asides)
        {
            DeleteQuietly(aside);
        }

        var published = new List<PublishedFile>(moves.Count);
        foreach ((string _, string to) in moves)
        {
            published.Add(new PublishedFile(to, new FileInfo(to).Length));
        }

        return published;
    }

    /// <summary>Lists which of the wanted files already exist in the target folder.</summary>
    /// <param name="targetDirectory">Target folder.</param>
    /// <param name="fileNames">Names of the files the export will write.</param>
    /// <returns>The names that exist.</returns>
    public static IReadOnlyList<string> FindExisting(string targetDirectory, IEnumerable<string> fileNames) =>
        fileNames.Where(n => File.Exists(Path.Combine(targetDirectory, n))).ToList();

    /// <summary>Builds the error for a file operation that failed: fixed message and hint, never a full path.</summary>
    /// <param name="ex">The I/O exception, kept as inner exception.</param>
    /// <returns>The error.</returns>
    public static BimproxyException FileFailure(Exception ex) =>
        new(
            ErrorCodes.RevitFailure,
            "BIMproxy could not write the export files in the folder.",
            "Check that the folder is writable, has free space, and that none of the files is open in another program (a PDF viewer or Navisworks, for example), then retry.",
            ex);

    private static void Restore(List<(string Original, string Aside)> asides, List<string> placed)
    {
        foreach (string file in placed)
        {
            DeleteQuietly(file);
        }

        foreach ((string original, string aside) in asides)
        {
            try
            {
                File.Move(aside, original);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The aside stays next to the target under its hidden name: the previous content is not lost.
                continue;
            }
        }
    }

    private static void DeleteQuietly(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked leftover is only clutter.
            return;
        }
    }

    /// <summary>Deletes a staging folder and what is left in it. Never throws: a leftover is only clutter.</summary>
    /// <param name="stagingDirectory">Staging folder.</param>
    public static void DeleteStaging(string stagingDirectory)
    {
        if (!Path.GetFileName(stagingDirectory).StartsWith(StagingPrefix, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked leftover must not hide the result of the export; the user can delete the hidden folder.
            return;
        }
    }

    private static BimproxyException Conflict(IReadOnlyList<string> existing)
    {
        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal)
        {
            [ExistingCountKey] = new ModelText(existing.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), false, DataClass.Technical),
        };
        for (int i = 0; i < existing.Count && i < MaxListedConflicts; i++)
        {
            details["existing" + (i + 1)] = new ModelText(existing[i], false, DataClass.FilePath);
        }

        return new BimproxyException(
            ErrorCodes.ConfirmationRequired,
            existing.Count + " file(s) of that name already exist in the folder: nothing was written.",
            "Ask the user whether to overwrite, then repeat the call with 'confirm': true. Or choose another 'fileName' or 'subfolder'.",
            details);
    }
}
