// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Expert;

/// <summary>The buttons a dialog answer can press, and the result code Revit expects for each (<c>DialogBoxShowingEventArgs.OverrideResult</c>).</summary>
public static class DialogButtons
{
    private static readonly Dictionary<string, int> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        // Standard Windows message box ids, accepted by message boxes and by task dialogs with standard buttons.
        ["ok"] = 1,
        ["cancel"] = 2,
        ["abort"] = 3,
        ["retry"] = 4,
        ["ignore"] = 5,
        ["yes"] = 6,
        ["no"] = 7,
        ["close"] = 8,

        // Custom task dialog buttons: 1001 for the left-most or top-most one.
        ["command_link_1"] = 1001,
        ["command_link_2"] = 1002,
        ["command_link_3"] = 1003,
        ["command_link_4"] = 1004,
    };

    /// <summary>Gets the button names, in a stable order.</summary>
    public static IReadOnlyList<string> Names { get; } =
        ["ok", "cancel", "yes", "no", "close", "retry", "ignore", "abort", "command_link_1", "command_link_2", "command_link_3", "command_link_4"];

    /// <summary>Gets the result code of a button.</summary>
    /// <param name="button">Button name.</param>
    /// <param name="code">The result code.</param>
    /// <returns>True when the button is known.</returns>
    public static bool TryGetResultCode(string? button, out int code)
    {
        code = 0;
        return button is not null && Codes.TryGetValue(button.Trim(), out code);
    }
}

/// <summary>A dialog answer found by <see cref="DialogAnswerPolicy"/>.</summary>
/// <param name="Button">Button name.</param>
/// <param name="ResultCode">Result code to give to Revit.</param>
/// <param name="Source">Where the answer comes from: <c>user_rule</c> or <c>ai_answer</c>.</param>
/// <param name="Pattern">The pattern that matched.</param>
public sealed record DialogAnswer(string Button, int ResultCode, string Source, string Pattern);

/// <summary>Pure matching of an open Revit dialog against the user's rules and the answers the AI registered (ADR 0027 §3).</summary>
public static class DialogAnswerPolicy
{
    /// <summary>Source of an answer that comes from a rule written by the user.</summary>
    public const string UserRuleSource = "user_rule";

    /// <summary>Source of an answer registered by the AI with <c>set_dialog_answers</c>.</summary>
    public const string AiAnswerSource = "ai_answer";

    /// <summary>
    /// Finds the answer for a dialog. Revit gives a dialog id (empty for plain message boxes) and a message, never a title, so a
    /// pattern matches the id (whole, ignoring case) or the message (as a part, ignoring case); '*' matches any characters.
    /// The AI's answers come first, because the user chose to let the AI decide; the user's rules come next.
    /// </summary>
    /// <param name="settings">The expert settings.</param>
    /// <param name="aiAnswers">Answers the AI registered for the current request (empty or null when none).</param>
    /// <param name="dialogId">Revit dialog id, may be empty.</param>
    /// <param name="message">Dialog message, may be null.</param>
    /// <returns>The answer, or null: the dialog is then left to the safe default.</returns>
    public static DialogAnswer? Decide(
        ExpertSettings settings,
        IReadOnlyList<DialogRule>? aiAnswers,
        string? dialogId,
        string? message)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        if (settings.DialogAnswers == DialogAnswerMode.Never)
        {
            return null;
        }

        if (settings.DialogAnswers == DialogAnswerMode.AsTheAiDecides && aiAnswers is not null)
        {
            DialogAnswer? fromAi = FirstMatch(aiAnswers, dialogId, message, AiAnswerSource);
            if (fromAi is not null)
            {
                return fromAi;
            }
        }

        return FirstMatch(settings.DialogRules, dialogId, message, UserRuleSource);
    }

    /// <summary>Returns whether a pattern matches a dialog id or message.</summary>
    /// <param name="pattern">The pattern.</param>
    /// <param name="dialogId">Dialog id, may be empty.</param>
    /// <param name="message">Dialog message, may be null.</param>
    /// <returns>True when it matches.</returns>
    public static bool Matches(string pattern, string? dialogId, string? message)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        string trimmed = pattern.Trim();
        if (!string.IsNullOrEmpty(dialogId) && WholeMatch(trimmed, dialogId!))
        {
            return true;
        }

        return !string.IsNullOrEmpty(message) && PartMatch(trimmed, message!);
    }

    private static DialogAnswer? FirstMatch(IReadOnlyList<DialogRule> rules, string? dialogId, string? message, string source)
    {
        foreach (DialogRule rule in rules)
        {
            if (rule is null || !DialogButtons.TryGetResultCode(rule.Button, out int code))
            {
                continue;
            }

            if (Matches(rule.Pattern, dialogId, message))
            {
                return new DialogAnswer(rule.Button.Trim().ToLowerInvariant(), code, source, rule.Pattern.Trim());
            }
        }

        return null;
    }

    private static bool WholeMatch(string pattern, string text) =>
        Regex.IsMatch(text, "^" + ToRegex(pattern) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static bool PartMatch(string pattern, string text) =>
        Regex.IsMatch(text, ToRegex(pattern), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromMilliseconds(50));

    private static string ToRegex(string pattern) =>
        string.Join(".*", Array.ConvertAll(pattern.Split('*'), Regex.Escape));
}

/// <summary>
/// Holds the answers the AI registered with <c>set_dialog_answers</c>. They are valid for the next call only: the call takes them
/// when it starts, and nobody else sees them again. Unused answers expire after <see cref="Lifetime"/>.
/// </summary>
public sealed class DialogAnswerRegistry
{
    /// <summary>How long registered answers wait for a call before they are dropped.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private IReadOnlyList<DialogRule> _answers = Array.Empty<DialogRule>();
    private DateTimeOffset _registeredAt;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="utcNow">Optional clock for tests.</param>
    public DialogAnswerRegistry(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Registers answers for the next call, replacing earlier ones.</summary>
    /// <param name="answers">The answers.</param>
    public void Register(IReadOnlyList<DialogRule> answers)
    {
        if (answers is null)
        {
            throw new ArgumentNullException(nameof(answers));
        }

        lock (_gate)
        {
            _answers = answers;
            _registeredAt = _utcNow();
        }
    }

    /// <summary>Takes the registered answers for a call: they are removed, so they never apply to a later call.</summary>
    /// <returns>The answers, empty when none or expired.</returns>
    public IReadOnlyList<DialogRule> TakeForCall()
    {
        lock (_gate)
        {
            IReadOnlyList<DialogRule> taken = _answers;
            _answers = Array.Empty<DialogRule>();
            return taken.Count > 0 && _utcNow() - _registeredAt <= Lifetime ? taken : Array.Empty<DialogRule>();
        }
    }
}
