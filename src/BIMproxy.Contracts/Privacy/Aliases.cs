// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;

namespace BIMproxy.Contracts.Privacy;

/// <summary>
/// Grammar of the aliases and masks sent to the AI instead of sensitive values. Part of the public contract:
/// tool descriptions and server instructions explain it to the AI.
/// </summary>
public static class Aliases
{
    /// <summary>Alias category of a client.</summary>
    public const string Client = "CLIENT";

    /// <summary>Alias category of a project name or number.</summary>
    public const string Project = "PROJECT";

    /// <summary>Alias category of a person.</summary>
    public const string Person = "PERSON";

    /// <summary>Alias category of a company or organization.</summary>
    public const string Company = "COMPANY";

    /// <summary>Alias category of a postal address.</summary>
    public const string Address = "ADDRESS";

    /// <summary>Alias category of a location other than an address (site name, coordinates).</summary>
    public const string Location = "LOCATION";

    /// <summary>Alias category of a folder path.</summary>
    public const string Path = "PATH";

    /// <summary>Alias category of a file name.</summary>
    public const string File = "FILE";

    /// <summary>Alias category of an e-mail address.</summary>
    public const string Email = "EMAIL";

    /// <summary>Alias category of a phone number.</summary>
    public const string Phone = "PHONE";

    /// <summary>Alias category of any other sensitive text (including real texts that look like an alias).</summary>
    public const string Text = "TEXT";

    /// <summary>Prefix of a fully masked value: <c>[MASKED:FreeText:42]</c> (class and original length).</summary>
    public const string MaskPrefix = "[MASKED:";

    /// <summary>Matches any alias-shaped token, e.g. <c>PERSON_3</c>.</summary>
    public static readonly Regex AliasPattern = new(
        @"\b(?:CLIENT|PROJECT|PERSON|COMPANY|ADDRESS|LOCATION|PATH|FILE|EMAIL|PHONE|TEXT)_[1-9][0-9]{0,5}\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Returns the default alias category of a data class.</summary>
    /// <param name="dataClass">The data class.</param>
    /// <returns>The category.</returns>
    public static string DefaultCategory(DataClass dataClass) => dataClass switch
    {
        DataClass.ProjectIdentity => Project,
        DataClass.Person => Person,
        DataClass.Location => Location,
        DataClass.FilePath => File,
        _ => Text,
    };
}
