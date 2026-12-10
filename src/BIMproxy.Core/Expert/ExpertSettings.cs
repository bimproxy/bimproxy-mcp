// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Expert;

/// <summary>Whether and how the AI may run free C# scripts in Revit (ADR 0027).</summary>
public enum ExpertMode
{
    /// <summary>No script runs (the default).</summary>
    Off = 0,

    /// <summary>Every script is shown to the user in a Revit dialog and runs only after Run.</summary>
    AskEachTime = 1,

    /// <summary>
    /// Scripts run without a dialog until Revit is closed; every script is still shown in the activity feed and the
    /// history.
    /// </summary>
    TrustUntilRevitCloses = 2,
}

/// <summary>What happens when Revit raises a dialog during a BIMproxy call (ADR 0027 §3).</summary>
public enum DialogAnswerMode
{
    /// <summary>Dialogs are never answered: the call is rolled back and fails with <c>revit_dialog_open</c> (the default).</summary>
    Never = 0,

    /// <summary>Dialogs that match a rule written by the user in the panel are answered.</summary>
    WithMyRules = 1,

    /// <summary>The AI may register answers with <c>set_dialog_answers</c> for the next call; the user's rules apply too.</summary>
    AsTheAiDecides = 2,
}

/// <summary>
/// A rule written by the user: a dialog that matches <paramref name="Pattern"/> is answered with <paramref
/// name="Button"/>.
/// </summary>
public sealed record DialogRule(string Pattern, string Button);

/// <summary>The <c>expert</c> section of the settings (ADR 0027): off by default, safe by default, unlimited by choice.</summary>
public sealed record ExpertSettings
{
    /// <summary>Maximum number of dialog rules.</summary>
    public const int MaxRules = 50;

    /// <summary>Maximum length of a rule pattern.</summary>
    public const int MaxPatternLength = 200;

    /// <summary>Initializes a new instance.</summary>
    public ExpertSettings(
        ExpertMode mode = ExpertMode.Off,
        bool allowFilesAndNetwork = false,
        bool allowPrograms = false,
        DialogAnswerMode dialogAnswers = DialogAnswerMode.Never,
        IReadOnlyList<DialogRule>? dialogRules = null)
    {
        Mode = mode;
        AllowFilesAndNetwork = allowFilesAndNetwork;
        AllowPrograms = allowPrograms;
        DialogAnswers = dialogAnswers;
        DialogRules = dialogRules ?? Array.Empty<DialogRule>();
    }

    /// <summary>Gets the settings with everything off (the default).</summary>
    public static ExpertSettings Default { get; } = new();

    /// <summary>Gets the expert mode.</summary>
    public ExpertMode Mode { get; }

    /// <summary>Whether scripts may use System.IO (except Path) and System.Net.</summary>
    public bool AllowFilesAndNetwork { get; }

    /// <summary>Whether scripts may start programs and use native or dynamic code.</summary>
    public bool AllowPrograms { get; }

    /// <summary>Gets how Revit dialogs are answered.</summary>
    public DialogAnswerMode DialogAnswers { get; }

    /// <summary>Gets the user's dialog rules, in order (the first match wins).</summary>
    public IReadOnlyList<DialogRule> DialogRules { get; }

    /// <summary>Whether scripts may run at all.</summary>
    public bool ScriptsEnabled => Mode != ExpertMode.Off;

    /// <summary>Returns whether a rule is valid: a short non-empty pattern and a known button.</summary>
    public static bool IsValidRule(DialogRule rule) =>
        rule is not null
        && !string.IsNullOrWhiteSpace(rule.Pattern)
        && rule.Pattern.Length <= MaxPatternLength
        && !rule.Pattern.Any(char.IsControl)
        && !rule.Button.Any(char.IsControl)
        && DialogButtons.TryGetResultCode(rule.Button, out _);

    /// <summary>Returns a copy whose rules are all valid (invalid ones dropped, at most <see cref="MaxRules"/> kept).</summary>
    public ExpertSettings Sanitized() =>
        new(Mode, AllowFilesAndNetwork, AllowPrograms, DialogAnswers, DialogRules.Where(IsValidRule).Take(MaxRules).ToArray());

    /// <summary>Returns a copy with another mode.</summary>
    public ExpertSettings WithMode(ExpertMode mode) => new(mode, AllowFilesAndNetwork, AllowPrograms, DialogAnswers, DialogRules);

    /// <summary>Returns a copy with other sub-options.</summary>
    public ExpertSettings WithPermissions(bool allowFilesAndNetwork, bool allowPrograms) =>
        new(Mode, allowFilesAndNetwork, allowPrograms, DialogAnswers, DialogRules);

    /// <summary>Returns a copy with another dialog answer mode.</summary>
    public ExpertSettings WithDialogAnswers(DialogAnswerMode dialogAnswers) =>
        new(Mode, AllowFilesAndNetwork, AllowPrograms, dialogAnswers, DialogRules);

    /// <summary>Returns a copy with other dialog rules.</summary>
    public ExpertSettings WithRules(IReadOnlyList<DialogRule> rules) =>
        new(Mode, AllowFilesAndNetwork, AllowPrograms, DialogAnswers, rules);

    /// <summary>Compares two settings by value (the rule list included).</summary>
    public bool Equals(ExpertSettings? other) =>
        other is not null
        && Mode == other.Mode
        && AllowFilesAndNetwork == other.AllowFilesAndNetwork
        && AllowPrograms == other.AllowPrograms
        && DialogAnswers == other.DialogAnswers
        && DialogRules.SequenceEqual(other.DialogRules);

    /// <inheritdoc />
    public override int GetHashCode() =>
        ((((((int)Mode * 397) ^ (AllowFilesAndNetwork ? 1 : 0)) * 397) ^ (AllowPrograms ? 1 : 0)) * 397 ^ (int)DialogAnswers) * 397 ^ DialogRules.Count;

    /// <summary>Describes what changed between two settings, in a short technical sentence for the audit journal.</summary>
    public static string Describe(ExpertSettings before, ExpertSettings after)
    {
        if (before is null)
        {
            throw new ArgumentNullException(nameof(before));
        }

        if (after is null)
        {
            throw new ArgumentNullException(nameof(after));
        }

        var parts = new List<string>();
        if (before.Mode != after.Mode)
        {
            parts.Add("mode " + before.Mode + " -> " + after.Mode);
        }

        if (before.AllowFilesAndNetwork != after.AllowFilesAndNetwork)
        {
            parts.Add("allowFilesAndNetwork " + before.AllowFilesAndNetwork + " -> " + after.AllowFilesAndNetwork);
        }

        if (before.AllowPrograms != after.AllowPrograms)
        {
            parts.Add("allowPrograms " + before.AllowPrograms + " -> " + after.AllowPrograms);
        }

        if (before.DialogAnswers != after.DialogAnswers)
        {
            parts.Add("dialogAnswers " + before.DialogAnswers + " -> " + after.DialogAnswers);
        }

        if (!before.DialogRules.SequenceEqual(after.DialogRules))
        {
            parts.Add("dialogRules " + before.DialogRules.Count + " -> " + after.DialogRules.Count);
        }

        return string.Join("; ", parts);
    }
}

/// <summary>An update of the expert settings: what they were and what they are now.</summary>
public sealed record ExpertSettingsChange(ExpertSettings Before, ExpertSettings After);
