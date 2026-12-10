// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Core.Expert;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>One answer a dialog rule can give: the button name that is stored, and the text shown in the list.</summary>
/// <param name="Name">Button name, see <see cref="DialogButtons"/>.</param>
/// <param name="Label">Text shown to the user.</param>
public sealed record RuleAnswerOption(string Name, string Label)
{
    /// <summary>Returns the text shown to the user: it is what the list draws and what a screen reader says.</summary>
    /// <returns>The label.</returns>
    public override string ToString() => Label;
}

/// <summary>
/// The answers a dialog rule can choose from, and how a choice is applied. No WPF and no resource lookup, so it is
/// unit tested.
/// </summary>
public static class RuleAnswers
{
    /// <summary>Prefix of the resource key of an answer: the button name follows.</summary>
    public const string LabelKeyPrefix = "Settings_ExpertButton_";

    /// <summary>Gets the answer of a new rule: the first known button.</summary>
    public static string Default => DialogButtons.Names[0];

    /// <summary>Returns the stored form of a button name, or the default answer when the name is not a known button.</summary>
    /// <param name="button">Button name as read from the settings.</param>
    /// <returns>A name of <see cref="DialogButtons.Names"/>.</returns>
    public static string Normalize(string? button) =>
        TryFind(button, out string known) ? known : Default;

    /// <summary>Returns the answer a rule has after the user picked one in the list.</summary>
    /// <param name="current">Answer of the rule before the choice.</param>
    /// <param name="chosen">Name picked in the list; null when the list has no selection.</param>
    /// <returns>The chosen name when it is a known button, otherwise the current answer.</returns>
    public static string Select(string current, string? chosen) =>
        TryFind(chosen, out string known) ? known : Normalize(current);

    /// <summary>Builds the list shown by the picker: every known button once, in the order of <see cref="DialogButtons.Names"/>.</summary>
    /// <param name="label">Returns the text of a resource key.</param>
    /// <returns>One option per button.</returns>
    public static IReadOnlyList<RuleAnswerOption> Options(Func<string, string> label)
    {
        if (label is null)
        {
            throw new ArgumentNullException(nameof(label));
        }

        return DialogButtons.Names.Select(name => new RuleAnswerOption(name, label(LabelKeyPrefix + name))).ToArray();
    }

    private static bool TryFind(string? button, out string known)
    {
        string candidate = (button ?? string.Empty).Trim();
        foreach (string name in DialogButtons.Names)
        {
            if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase))
            {
                known = name;
                return true;
            }
        }

        known = string.Empty;
        return false;
    }
}
