// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// User and enterprise dictionaries of sensitive terms. Format: UTF-8 text, one term per line, optional
/// <c>CATEGORY:</c> prefix (an alias category such as <c>CLIENT</c> or <c>PERSON</c>; default <c>TEXT</c>), lines starting
/// with <c>#</c> are comments. Duplicates (after case and accent normalization) are merged, the first one wins: the
/// enterprise dictionary is read first. Malformed lines are reported, never fatal; problems never contain the line text.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711", Justification = "A dictionary of sensitive terms (specification wording), not a collection type.")]
public static class SensitiveDictionary
{
    /// <summary>Maximum size of one dictionary file.</summary>
    public const long MaxFileBytes = 16L * 1024 * 1024;

    /// <summary>Maximum length of one term.</summary>
    public const int MaxTermLength = 256;

    /// <summary>Dictionary terms shorter than this (normalized) are rejected: too noisy for a user-typed list.</summary>
    public const int MinimumTermLength = 3;

    private static readonly HashSet<string> KnownCategories = new(StringComparer.Ordinal)
    {
        Aliases.Client, Aliases.Project, Aliases.Person, Aliases.Company, Aliases.Address, Aliases.Location,
        Aliases.Path, Aliases.File, Aliases.Email, Aliases.Phone, Aliases.Text,
    };

    /// <summary>Gets the default user dictionary path: <c>%LOCALAPPDATA%\BIMproxy\privacy\dictionary.txt</c>.</summary>
    public static string DefaultUserPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BIMproxy",
        "privacy",
        "dictionary.txt");

    /// <summary>Loads the enterprise dictionary (when a path is given) then the user dictionary.</summary>
    /// <param name="userPath">User dictionary path; a missing file is not a problem.</param>
    /// <param name="enterprisePath">Optional enterprise dictionary path; a missing file is reported.</param>
    /// <returns>Merged terms and problems.</returns>
    public static SensitiveDictionaryResult Load(string userPath, string? enterprisePath = null)
    {
        if (userPath is null)
        {
            throw new ArgumentNullException(nameof(userPath));
        }

        var terms = new List<SensitiveTerm>();
        var problems = new List<DictionaryProblem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (enterprisePath is not null)
        {
            LoadFile(enterprisePath, DictionarySource.Enterprise, required: true, terms, problems, seen);
        }

        LoadFile(userPath, DictionarySource.User, required: false, terms, problems, seen);
        return new SensitiveDictionaryResult(terms, problems);
    }

    /// <summary>Parses dictionary text (exposed for tests and for dictionaries obtained another way).</summary>
    /// <param name="content">The dictionary content.</param>
    /// <param name="source">Where it comes from.</param>
    /// <returns>Terms and problems.</returns>
    public static SensitiveDictionaryResult Parse(string content, DictionarySource source)
    {
        if (content is null)
        {
            throw new ArgumentNullException(nameof(content));
        }

        var terms = new List<SensitiveTerm>();
        var problems = new List<DictionaryProblem>();
        ParseInto(content, source, terms, problems, new HashSet<string>(StringComparer.Ordinal));
        return new SensitiveDictionaryResult(terms, problems);
    }

    private static void LoadFile(
        string path,
        DictionarySource source,
        bool required,
        List<SensitiveTerm> terms,
        List<DictionaryProblem> problems,
        HashSet<string> seen)
    {
        string content;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                if (required)
                {
                    problems.Add(new DictionaryProblem(source, 0, DictionaryProblemKind.FileNotFound));
                }

                return;
            }

            if (info.Length > MaxFileBytes)
            {
                problems.Add(new DictionaryProblem(source, 0, DictionaryProblemKind.FileTooLarge));
                return;
            }

            // Strict UTF-8 (BOM accepted): invalid bytes are reported instead of silently replaced.
            content = File.ReadAllText(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
        }
        catch (DecoderFallbackException)
        {
            problems.Add(new DictionaryProblem(source, 0, DictionaryProblemKind.InvalidEncoding));
            return;
        }
        catch (IOException)
        {
            problems.Add(new DictionaryProblem(source, 0, DictionaryProblemKind.Unreadable));
            return;
        }
        catch (UnauthorizedAccessException)
        {
            problems.Add(new DictionaryProblem(source, 0, DictionaryProblemKind.Unreadable));
            return;
        }

        ParseInto(content, source, terms, problems, seen);
    }

    private static void ParseInto(
        string content,
        DictionarySource source,
        List<SensitiveTerm> terms,
        List<DictionaryProblem> problems,
        HashSet<string> seen)
    {
        if (content.Length > 0 && content[0] == '﻿')
        {
            content = content.Substring(1);
        }

        int lineNumber = 0;
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            string category = Aliases.Text;
            string value = trimmed;
            int colon = trimmed.IndexOf(':');
            if (colon > 0 && IsCategoryToken(trimmed, colon))
            {
                string prefix = trimmed.Substring(0, colon).ToUpperInvariant();
                if (!KnownCategories.Contains(prefix))
                {
                    problems.Add(new DictionaryProblem(source, lineNumber, DictionaryProblemKind.UnknownCategory));
                    continue;
                }

                category = prefix;
                value = trimmed.Substring(colon + 1).Trim();
            }

            if (value.Length == 0)
            {
                problems.Add(new DictionaryProblem(source, lineNumber, DictionaryProblemKind.EmptyTerm));
                continue;
            }

            if (value.Length > MaxTermLength)
            {
                problems.Add(new DictionaryProblem(source, lineNumber, DictionaryProblemKind.TermTooLong));
                continue;
            }

            if (HasControlCharacter(value))
            {
                problems.Add(new DictionaryProblem(source, lineNumber, DictionaryProblemKind.InvalidCharacters));
                continue;
            }

            string key = TextNormalizer.Normalize(value);
            if (key.Length < MinimumTermLength)
            {
                problems.Add(new DictionaryProblem(source, lineNumber, DictionaryProblemKind.TermTooShort));
                continue;
            }

            if (!seen.Add(key))
            {
                continue;
            }

            terms.Add(new SensitiveTerm(value, category, source));
        }
    }

    // "CLIENT: Acme" is a prefix; "Note: call back" or "http://x" are plain terms (prefix must be letters only, no space).
    private static bool IsCategoryToken(string line, int colon)
    {
        if (colon + 2 < line.Length && line[colon + 1] == '/' && line[colon + 2] == '/')
        {
            return false;
        }

        bool allUpper = true;
        for (int i = 0; i < colon; i++)
        {
            char c = line[i];
            if (c is >= 'a' and <= 'z')
            {
                allUpper = false;
            }
            else if (c is not (>= 'A' and <= 'Z'))
            {
                return false;
            }
        }

        return allUpper || KnownCategories.Contains(line.Substring(0, colon).ToUpperInvariant());
    }

    private static bool HasControlCharacter(string value)
    {
        foreach (char c in value)
        {
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Origin of a dictionary term.</summary>
public enum DictionarySource
{
    /// <summary>The user dictionary.</summary>
    User,

    /// <summary>The enterprise dictionary.</summary>
    Enterprise,
}

/// <summary>A sensitive term from a dictionary.</summary>
/// <param name="Value">The term as written.</param>
/// <param name="Category">Alias category.</param>
/// <param name="Source">Where it comes from.</param>
public sealed record SensitiveTerm(string Value, string Category, DictionarySource Source);

/// <summary>Kind of dictionary problem.</summary>
public enum DictionaryProblemKind
{
    /// <summary>The enterprise file does not exist.</summary>
    FileNotFound,

    /// <summary>The file is larger than <see cref="SensitiveDictionary.MaxFileBytes"/>.</summary>
    FileTooLarge,

    /// <summary>The file cannot be read.</summary>
    Unreadable,

    /// <summary>The file is not valid UTF-8.</summary>
    InvalidEncoding,

    /// <summary>The <c>CATEGORY:</c> prefix is not a known alias category.</summary>
    UnknownCategory,

    /// <summary>Nothing after the prefix.</summary>
    EmptyTerm,

    /// <summary>Shorter than 3 normalized characters: never matched.</summary>
    TermTooShort,

    /// <summary>Longer than <see cref="SensitiveDictionary.MaxTermLength"/>.</summary>
    TermTooLong,

    /// <summary>Contains control or invisible formatting characters.</summary>
    InvalidCharacters,
}

/// <summary>A dictionary problem. Never carries the line text (it may be sensitive).</summary>
/// <param name="Source">Which dictionary.</param>
/// <param name="Line">1-based line number, 0 for the whole file.</param>
/// <param name="Kind">The problem.</param>
public sealed record DictionaryProblem(DictionarySource Source, int Line, DictionaryProblemKind Kind);

/// <summary>Result of loading dictionaries.</summary>
/// <param name="Terms">Merged terms, in load order.</param>
/// <param name="Problems">Problems found.</param>
public sealed record SensitiveDictionaryResult(IReadOnlyList<SensitiveTerm> Terms, IReadOnlyList<DictionaryProblem> Problems);
