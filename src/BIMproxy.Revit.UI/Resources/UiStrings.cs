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

    /// <summary>Gets a localized string by resource key, falling back to <paramref name="key"/> if missing.</summary>
    /// <param name="key">Resource key.</param>
    /// <param name="culture">Optional culture override; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    /// <returns>The localized text.</returns>
    public static string Get(string key, CultureInfo? culture = null) =>
        Manager.GetString(key, culture ?? CultureInfo.CurrentUICulture) ?? key;

    /// <summary>Formats a localized string template with arguments.</summary>
    /// <param name="key">Resource key.</param>
    /// <param name="args">Format arguments.</param>
    /// <returns>The formatted localized text.</returns>
    public static string Format(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);

    /// <summary>Gets the localized short label for a <see cref="UiState"/>.</summary>
    /// <param name="state">The UI state.</param>
    /// <returns>The short label.</returns>
    public static string StateLabel(UiState state) =>
        Get(StatePresentationMapper.Describe(state).LabelKey);

    /// <summary>Gets a short plain-language text for an error code (compact panel); a generic text when unknown.</summary>
    /// <param name="errorCode">The error code, e.g. <c>invalid_arguments</c>.</param>
    /// <returns>Localized text.</returns>
    public static string ErrorLabel(string errorCode)
    {
        string text = Get("Error_" + errorCode);
        return string.Equals(text, "Error_" + errorCode, System.StringComparison.Ordinal) ? Get("Error_Generic") : text;
    }

    /// <summary>
    /// Says what a pending write does in a natural sentence ("1 element will be created", "3 elements will be modified and 1 deleted"):
    /// zero parts are left out, singular and plural follow the count.
    /// </summary>
    /// <param name="created">Elements created.</param>
    /// <param name="modified">Elements modified.</param>
    /// <param name="deleted">Elements deleted.</param>
    /// <returns>The sentence, empty when nothing changes.</returns>
    public static string ImpactSentence(int created, int modified, int deleted) =>
        ApprovalImpact.Compose(
            ApprovalImpact.Parts(created, modified, deleted),
            (part, first) => Format(
                "Impact_" + (first ? "First_" : "Next_") + part.Kind + (part.Count == 1 ? "_One" : "_Many"),
                part.Count),
            Get("Impact_Separator"),
            Get("Impact_LastSeparator"));

    /// <summary>
    /// Says what a script waiting for approval is about, in the user's language: the purpose the AI gave, what the static checks
    /// allowed only because the user enabled it (codes of <c>ScriptNotes</c>), and the number of lines of code.
    /// </summary>
    /// <param name="purpose">Purpose given by the AI.</param>
    /// <param name="reason">Comma separated note codes, or null.</param>
    /// <param name="code">Full code of the script.</param>
    /// <returns>The summary, on several lines.</returns>
    public static string ScriptApprovalSummary(string purpose, string? reason, string code)
    {
        var text = new System.Text.StringBuilder(purpose);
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
    /// <param name="toolName">The MCP tool name.</param>
    /// <returns>Plain-language label.</returns>
    public static string ToolPastLabel(string toolName)
    {
        string? key = ToolLabelCatalog.GetPastLabelKey(toolName);
        return key is not null ? Get(key) : ToolLabelCatalog.FormatFallback(toolName);
    }

    /// <summary>Gets the plain-language active label of a tool (used in the CurrentActionCard).</summary>
    /// <param name="toolName">The MCP tool name.</param>
    /// <returns>Plain-language label.</returns>
    public static string ToolActiveLabel(string toolName)
    {
        string? key = ToolLabelCatalog.GetActiveLabelKey(toolName);
        return key is not null ? Get(key) : ToolLabelCatalog.FormatFallback(toolName);
    }

    /// <summary>Formats a <see cref="HistoryDayGroup"/> header label.</summary>
    /// <param name="group">The day group.</param>
    /// <returns>Localized day group header.</returns>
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
            _ => group.Date.ToString("D", CultureInfo.CurrentCulture).ToUpper(CultureInfo.CurrentCulture),
        };
    }
}
