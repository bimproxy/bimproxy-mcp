// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Resources;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Resources;

/// <summary>Localized UI strings backed by <c>Resources/Strings.resx</c> (English default, French satellite).</summary>
public static class UiStrings
{
    private static readonly ResourceManager Manager = new("BIMproxy.Revit.UI.Resources.Strings", typeof(UiStrings).Assembly);

    private static CultureInfo _culture = CultureInfo.GetCultureInfo(UiLanguage.English);

    /// <summary>
    /// Gets or sets the language of every text of the panel. It is English until the panel applies the language the user chose;
    /// the language of Revit or Windows plays no part. A null value puts English back.
    /// </summary>
    public static CultureInfo Culture
    {
        get => _culture;
        set => _culture = value ?? CultureInfo.GetCultureInfo(UiLanguage.English);
    }

    /// <summary>Gets a localized string by resource key, falling back to <paramref name="key"/> if missing.</summary>
    /// <param name="key">Resource key</param>
    /// <param name="culture">Optional culture override; defaults to <see cref="Culture"/> (the language of the panel)</param>
    public static string Get(string key, CultureInfo? culture = null) =>
        Manager.GetString(key, culture ?? Culture) ?? key;

    /// <summary>Formats a localized string template with arguments.</summary>
    public static string Format(string key, params object[] args) =>
        string.Format(Culture, Get(key), args);

    /// <summary>Gets the localized short label for a <see cref="UiState"/>.</summary>
    public static string StateLabel(UiState state) =>
        Get(StatePresentationMapper.Describe(state).LabelKey);

    /// <summary>Gets a short plain-language text for an error code (compact panel); a generic text when unknown.</summary>
    public static string ErrorLabel(string errorCode)
    {
        string text = Get("Error_" + errorCode);
        return string.Equals(text, "Error_" + errorCode, System.StringComparison.Ordinal) ? Get("Error_Generic") : text;
    }

    /// <summary>Says what a pending write does in a natural sentence ("1 element will be created", "3 elements will be modified and 1 deleted"): zero parts are left out, singular and plural follow the count.</summary>
    /// <returns>The sentence, empty when nothing changes</returns>
    public static string ImpactSentence(int created, int modified, int deleted) =>
        ApprovalImpact.Compose(
            ApprovalImpact.Parts(created, modified, deleted),
            (part, first) => Format(
                "Impact_" + (first ? "First_" : "Next_") + part.Kind + (part.Count == 1 ? "_One" : "_Many"),
                part.Count),
            Get("Impact_Separator"),
            Get("Impact_LastSeparator"));

    /// <summary>Says what a script waiting for approval is about, in the user's language.</summary>
    /// <param name="purpose">Purpose given by the AI</param>
    /// <param name="reason">Comma separated note codes, or null</param>
    /// <param name="code">Full code of the script</param>
    /// <param name="module">Name of the saved module the card is about, or null</param>
    /// <param name="moduleApprovedAtUtc">Date the user approved the module that is run; null when the card asks to save it</param>
    public static string ScriptApprovalSummary(string purpose, string? reason, string code, string? module = null, DateTimeOffset? moduleApprovedAtUtc = null)
    {
        var text = new System.Text.StringBuilder();
        if (module is not null)
        {
            // A saved module: said in the user's language, from data (name, date), never from a sentence written by the server.
            _ = text.AppendLine(moduleApprovedAtUtc is { } approved
                ? Format("ScriptApproval_ModuleRun", module, approved.ToLocalTime().ToString("d", Culture))
                : Format("ScriptApproval_ModuleSave", module));
        }

        _ = text.Append(purpose);
        if (!string.IsNullOrWhiteSpace(reason))
        {
            foreach (string noteCode in reason!.Split(','))
            {
                string key = "ScriptApproval_Note_" + noteCode.Trim();
                string note = Get(key);
                if (!string.Equals(note, key, StringComparison.Ordinal))
                {
                    _ = text.Append(Environment.NewLine).Append(note);
                }
            }
        }

        // Said plainly on every script: it sees the real names, and anonymization does not apply inside the script.
        _ = text.Append(Environment.NewLine).Append(Get("ScriptApproval_PrivacyWarning"));
        int lines = (code ?? string.Empty).Split('\n').Length;
        return text.Append(Environment.NewLine)
            .Append(Format(lines == 1 ? "Overlay_CodeLines_One" : "Overlay_CodeLines_Many", lines))
            .ToString();
    }

    /// <summary>Gets the plain-language past-tense label of a tool (used in Recent and compact summaries).</summary>
    public static string ToolPastLabel(string toolName)
    {
        string? key = ToolLabelCatalog.GetPastLabelKey(toolName);
        return key is not null ? Get(key) : ToolLabelCatalog.FormatFallback(toolName);
    }

    /// <summary>Gets the plain-language active label of a tool (used in the CurrentActionCard).</summary>
    public static string ToolActiveLabel(string toolName)
    {
        string? key = ToolLabelCatalog.GetActiveLabelKey(toolName);
        return key is not null ? Get(key) : ToolLabelCatalog.FormatFallback(toolName);
    }

    /// <summary>Formats a <see cref="HistoryDayGroup"/> header label.</summary>
    public static string FormatDayGroup(HistoryDayGroup group)
    {
        if (group is null)
        {
            throw new ArgumentNullException(nameof(group));
        }

        return group.Kind switch
        {
            DayGroupKind.Today => Get("History_DayToday"),
            DayGroupKind.Yesterday => Get("History_DayYesterday"),
            _ => group.Date.ToString("D", Culture).ToUpper(Culture),
        };
    }
}
