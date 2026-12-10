// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Chooses the alias category of a name read in a model field that holds either a person or a company (revision
/// "issued by", "issued to"): a company when the company detector recognizes it, otherwise a person.
/// </summary>
public static class PartyNameClassifier
{
    /// <summary>Tells whether a word is common architecture vocabulary (so it must not be registered as a sensitive value).</summary>
    public static bool IsBuildingWord(string word) => NameDetector.IsStopWord(word ?? throw new ArgumentNullException(nameof(word)));

    /// <summary>Gets the alias category of a party name.</summary>
    public static string CategoryOf(string name)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        foreach (PiiSpan span in NameDetector.Find(name))
        {
            if (span.Category == Aliases.Company)
            {
                return Aliases.Company;
            }
        }

        return Aliases.Person;
    }
}
