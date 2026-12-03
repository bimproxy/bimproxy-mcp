// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Chooses the alias category of a name read in a model field that holds either a person or a company
/// (revision "issued by", "issued to"): a company when the company detector recognizes it, otherwise a person.
/// </summary>
public static class PartyNameClassifier
{
    /// <summary>Tells whether a word is common architecture vocabulary (so it must not be registered as a sensitive value).</summary>
    /// <param name="word">The word, any case.</param>
    /// <returns>True when it is in the stop list.</returns>
    public static bool IsBuildingWord(string word) => NameDetector.IsStopWord(word ?? throw new ArgumentNullException(nameof(word)));

    /// <summary>Gets the alias category of a party name.</summary>
    /// <param name="name">The name as written in the model.</param>
    /// <returns><see cref="Aliases.Company"/> or <see cref="Aliases.Person"/>.</returns>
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
