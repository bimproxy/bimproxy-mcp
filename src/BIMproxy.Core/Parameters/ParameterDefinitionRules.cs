// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Parameters;

/// <summary>Pure validation of the arguments of the parameter definition tools (no Revit API).</summary>
public static class ParameterDefinitionRules
{
    /// <summary>Maximum length of a parameter name.</summary>
    public const int MaxNameLength = 250;

    /// <summary>Maximum number of categories of one binding.</summary>
    public const int MaxCategories = 100;

    private static readonly char[] ForbiddenNameCharacters = ['\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~'];

    /// <summary>Tests whether a name contains a filter text, ignoring case.</summary>
    /// <param name="name">Parameter name.</param>
    /// <param name="filter">Filter text.</param>
    /// <returns>True when the name contains the text.</returns>
    public static bool NameMatches(string? name, string filter) =>
        name is not null && CultureInfo.InvariantCulture.CompareInfo.IndexOf(name, filter, CompareOptions.OrdinalIgnoreCase) >= 0;

    /// <summary>Checks a parameter name and returns it trimmed.</summary>
    /// <param name="name">Name given by the caller.</param>
    /// <returns>The trimmed name.</returns>
    public static string ValidateName(string? name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
        {
            throw Invalid("'name' must be 1 to 250 characters.", "Pass the parameter name, for example 'Code CCTP'.");
        }

        if (trimmed.Any(char.IsControl))
        {
            throw Invalid("A parameter name cannot contain control characters (tab, line break...).", "Use a single-line name made of printable characters.");
        }

        int bad = trimmed.IndexOfAny(ForbiddenNameCharacters);
        if (bad >= 0)
        {
            throw Invalid(
                "A parameter name cannot contain the character '" + trimmed[bad] + "'.",
                "Remove the characters \\ : { } [ ] | ; < > ? ` ~ from the name.");
        }

        return trimmed;
    }

    /// <summary>Checks a data type short name against the allowed ones and returns it lower-cased.</summary>
    /// <param name="dataType">Short name given by the caller.</param>
    /// <param name="allowed">Allowed short names.</param>
    /// <returns>The normalized short name.</returns>
    public static string ValidateDataType(string? dataType, IReadOnlyList<string> allowed)
    {
        string normalized = (dataType ?? string.Empty).Trim().ToLowerInvariant();
        if (!allowed.Contains(normalized))
        {
            throw Invalid(
                normalized.Length == 0 ? "'dataType' is required." : "'dataType' is not supported.",
                "Use one of: " + string.Join(", ", allowed) + ".");
        }

        return normalized;
    }

    /// <summary>Checks a parameter group short name and returns it lower-cased; null or empty gives the default group.</summary>
    /// <param name="group">Short name given by the caller.</param>
    /// <returns>The normalized short name.</returns>
    public static string ValidateGroup(string? group)
    {
        string normalized = (group ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return ParameterVocabulary.DefaultGroup;
        }

        if (!ParameterVocabulary.Groups.Contains(normalized))
        {
            throw Invalid("'group' is not supported.", "Use one of: " + string.Join(", ", ParameterVocabulary.Groups) + ".");
        }

        return normalized;
    }

    /// <summary>Checks a list of category identifiers (1 to 100, no blank entry) and removes duplicates.</summary>
    /// <param name="categories">Identifiers given by the caller.</param>
    /// <returns>The distinct identifiers, in order.</returns>
    public static IReadOnlyList<string> ValidateCategories(IReadOnlyList<string>? categories)
    {
        if (categories is not { Count: > 0 } || categories.Count > MaxCategories)
        {
            throw Invalid("'categories' needs 1 to 100 category ids.", "Pass category ids such as 'OST_Walls' and 'OST_Doors' (see list_categories).");
        }

        if (categories.Any(string.IsNullOrWhiteSpace))
        {
            throw Invalid("'categories' contains an empty entry.", "Pass category ids such as 'OST_Walls'.");
        }

        return categories.Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Parses a shared parameter GUID.</summary>
    /// <param name="text">GUID text given by the caller.</param>
    /// <returns>The GUID.</returns>
    public static Guid ParseGuid(string? text)
    {
        if (!Guid.TryParse(text, out Guid parsed) || parsed == Guid.Empty)
        {
            throw Invalid("'guid' is not a valid GUID.", "Pass the GUID as returned by list_parameter_definitions, for example 'e2a4d1c0-5b7f-4a39-9d6e-0f1c2b3a4d5e'.");
        }

        return parsed;
    }

    /// <summary>Checks the extension of a shared parameter file path (a relative path below an allowed folder).</summary>
    /// <param name="path">Relative path given by the caller.</param>
    /// <returns>The trimmed path.</returns>
    public static string ValidateSharedFilePath(string? path)
    {
        string trimmed = (path ?? string.Empty).Trim();
        if (!trimmed.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("A shared parameter file is a '.txt' file.", "Pass a 'path' ending with '.txt' below the folder alias, for example 'params/Shared.txt'.");
        }

        return trimmed;
    }

    /// <summary>Checks that the beginning of an existing '.txt' file looks like a Revit shared parameter file (or is empty).</summary>
    /// <param name="start">First characters of the file, as read with the file's own encoding.</param>
    /// <returns>True when the text is empty or starts with the Revit header or the META line.</returns>
    public static bool LooksLikeSharedParameterFile(string? start)
    {
        string text = (start ?? string.Empty).TrimStart('﻿', ' ', '\t', '\r', '\n');
        return text.Length == 0
            || text.StartsWith("# This is a Revit shared parameter file", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("*META", StringComparison.Ordinal);
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
