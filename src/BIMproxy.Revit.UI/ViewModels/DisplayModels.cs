// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Resources;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>Display item for one row of the Compact panel's "Recent" list.</summary>
/// <param name="CallId">Call identifier.</param>
/// <param name="Tool">Raw tool name.</param>
/// <param name="PrimaryText">Plain-language action label (e.g. "Listed levels").</param>
/// <param name="SecondaryText">Concise metadata (duration or error code).</param>
/// <param name="TimeText">Relative time label.</param>
/// <param name="IconKey">Vector icon resource key.</param>
/// <param name="Tone">Semantic colour tone.</param>
/// <param name="AccessibleName">Screen reader text.</param>
public sealed record CompactActionItem(
    string CallId,
    string Tool,
    string PrimaryText,
    string SecondaryText,
    string TimeText,
    string IconKey,
    UiTone Tone,
    string AccessibleName);

/// <summary>Display item for one row of the Expanded window's "Activity" live feed.</summary>
/// <param name="CallId">Call identifier.</param>
/// <param name="Tool">Raw tool name.</param>
/// <param name="PlainLabel">Plain-language action label.</param>
/// <param name="StateLabel">Localized state label.</param>
/// <param name="IconKey">Vector icon resource key.</param>
/// <param name="Tone">Semantic colour tone.</param>
/// <param name="TimeText">Local start time.</param>
/// <param name="DurationText">Formatted duration, or empty while running.</param>
/// <param name="ErrorCode">Optional error code.</param>
public sealed record ActivityFeedItem(
    string CallId,
    string Tool,
    string PlainLabel,
    string StateLabel,
    string IconKey,
    UiTone Tone,
    string TimeText,
    string DurationText,
    string? ErrorCode);

/// <summary>
/// Flat virtualized item in the Expanded window's History list: either a day separator header
/// or a selectable audited tool call with its preformatted detail fields.
/// </summary>
public sealed class HistoryListItem
{
    private HistoryListItem(
        bool isDayHeader,
        string dayHeaderText,
        AuditRecord? record,
        string callId,
        string tool,
        string plainLabel,
        string stateLabel,
        string iconKey,
        UiTone tone,
        string metaText,
        string timeText,
        string timestampText,
        string durationText,
        string privacyLevelText,
        string clientNameText,
        string approvalText,
        string? errorCode,
        string formattedArgumentsJson,
        string formattedResponseJson)
    {
        IsDayHeader = isDayHeader;
        DayHeaderText = dayHeaderText;
        Record = record;
        CallId = callId;
        Tool = tool;
        PlainLabel = plainLabel;
        StateLabel = stateLabel;
        IconKey = iconKey;
        Tone = tone;
        MetaText = metaText;
        TimeText = timeText;
        TimestampText = timestampText;
        DurationText = durationText;
        PrivacyLevelText = privacyLevelText;
        ClientNameText = clientNameText;
        ApprovalText = approvalText;
        ErrorCode = errorCode;
        FormattedArgumentsJson = formattedArgumentsJson;
        FormattedResponseJson = formattedResponseJson;
    }

    /// <summary>Gets a value indicating whether this item is a day section header.</summary>
    public bool IsDayHeader { get; }

    /// <summary>Gets the uppercase day header text (e.g. "TODAY").</summary>
    public string DayHeaderText { get; }

    /// <summary>Gets the underlying audit record, or null for day headers.</summary>
    public AuditRecord? Record { get; }

    /// <summary>Gets the call identifier.</summary>
    public string CallId { get; }

    /// <summary>Gets the raw MCP tool name (kept as is in History details).</summary>
    public string Tool { get; }

    /// <summary>Gets the plain-language label.</summary>
    public string PlainLabel { get; }

    /// <summary>Gets the localized state label.</summary>
    public string StateLabel { get; }

    /// <summary>Gets the vector icon key.</summary>
    public string IconKey { get; }

    /// <summary>Gets the semantic colour tone.</summary>
    public UiTone Tone { get; }

    /// <summary>Gets the one-line row metadata (tool + duration, or tool + plain reason).</summary>
    public string MetaText { get; }

    /// <summary>Gets the short local time shown on the right of the row.</summary>
    public string TimeText { get; }

    /// <summary>Gets the full local timestamp shown in the detail header.</summary>
    public string TimestampText { get; }

    /// <summary>Gets the formatted duration.</summary>
    public string DurationText { get; }

    /// <summary>Gets the recorded privacy level label.</summary>
    public string PrivacyLevelText { get; }

    /// <summary>Gets the recorded MCP client name.</summary>
    public string ClientNameText { get; }

    /// <summary>Gets the recorded approval decision.</summary>
    public string ApprovalText { get; }

    /// <summary>Gets the plain reason of a non-success call (shown as the icon tooltip), empty for a success.</summary>
    public string ReasonText { get; private init; } = string.Empty;

    /// <summary>Gets a value indicating whether the row has a plain reason (tooltip enabled).</summary>
    public bool HasReason => ReasonText.Length > 0;

    /// <summary>Gets the secondary line of an undo conflict ("Revit's own Undo still works"), empty otherwise.</summary>
    public string UndoNoteText { get; private init; } = string.Empty;

    /// <summary>Gets a value indicating whether the details show the undo note.</summary>
    public bool HasUndoNote => UndoNoteText.Length > 0;

    /// <summary>Gets the error code when failed, else null.</summary>
    public string? ErrorCode { get; }

    /// <summary>Gets a value indicating whether this call has an error code.</summary>
    public bool HasError => !string.IsNullOrEmpty(ErrorCode);

    /// <summary>
    /// Gets a value indicating whether the code is not a real failure (undo conflict, request adjusted by the AI,
    /// refused or cancelled call): shown in a neutral colour.
    /// </summary>
    public bool IsInformational => HasError && !ErrorPresentation.IsRealFailure(ErrorCode);

    /// <summary>Gets a value indicating whether the code is a real error (red in the details strip).</summary>
    public bool IsRealError => HasError && !IsInformational;

    /// <summary>Gets the formatted request JSON.</summary>
    public string FormattedArgumentsJson { get; }

    /// <summary>Gets the exact journaled raw response JSON (pretty-printed for readability).</summary>
    public string FormattedResponseJson { get; }

    /// <summary>Creates a day header item.</summary>
    /// <param name="label">Localized day label.</param>
    /// <returns>The header item.</returns>
    public static HistoryListItem DayHeader(string label) =>
        new(
            isDayHeader: true,
            dayHeaderText: label,
            record: null,
            callId: string.Empty,
            tool: string.Empty,
            plainLabel: string.Empty,
            stateLabel: string.Empty,
            iconKey: string.Empty,
            tone: UiTone.Neutral,
            metaText: string.Empty,
            timeText: string.Empty,
            timestampText: string.Empty,
            durationText: string.Empty,
            privacyLevelText: string.Empty,
            clientNameText: string.Empty,
            approvalText: string.Empty,
            errorCode: null,
            formattedArgumentsJson: string.Empty,
            formattedResponseJson: string.Empty);

    /// <summary>Creates a call row item from an <see cref="AuditRecord"/>.</summary>
    /// <param name="record">The audit record.</param>
    /// <param name="nowLocal">Current local timestamp.</param>
    /// <param name="isUndone">True when this call was undone via <c>undo_action</c> or the History Undo button.</param>
    /// <returns>The call item.</returns>
    public static HistoryListItem FromRecord(AuditRecord record, DateTimeOffset nowLocal, bool isUndone = false)
    {
        if (record is null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        AuditEntry entry = record.Entry;
        UiState state = HistoryPresenter.ResolveState(entry);
        StatePresentation presentation = StatePresentationMapper.Describe(state);
        ErrorKind? errorKind = state == UiState.Error ? ErrorPresentation.Classify(entry.ErrorCode) : null;
        if (errorKind is ErrorKind.AiAdjusted)
        {
            // The AI sent a request it adjusts by itself: grey and calm in the history, never red.
            presentation = presentation with { IconKey = "Icon.Circle", Tone = UiTone.Neutral, IsAssertive = false };
        }
        else if (errorKind is ErrorKind.Refused)
        {
            presentation = presentation with { IconKey = "Icon.Cross", Tone = UiTone.Neutral, IsAssertive = false };
        }
        else if (errorKind is ErrorKind.Informational)
        {
            // "Can no longer be undone" is information, not a failure the user must act on.
            presentation = presentation with { IconKey = FeedbackRules.InfoIconKey, Tone = FeedbackRules.InfoTone, IsAssertive = false };
        }

        // The past label ("Parameters changed") claims a change: only a completed call earns it. Any other call is
        // named by what was attempted ("Changing parameters"), and its state says what happened.
        string plainLabel = state == UiState.Completed ? UiStrings.ToolPastLabel(entry.Tool) : UiStrings.ToolActiveLabel(entry.Tool);
        string durationText = HistoryPresenter.FormatDuration(entry.DurationMs, CultureInfo.CurrentCulture);
        string stateLabel = state == UiState.Completed
            ? UiStrings.StateLabel(state) + " · " + durationText
            : errorKind is ErrorKind.AiAdjusted ? UiStrings.Get("State_AiAdjusted")
            : errorKind is ErrorKind.Informational ? UiStrings.Get("State_Info")
            : UiStrings.StateLabel(state);
        string reason = PlainReason(entry.ErrorCode);
        string metaText = reason.Length > 0
            ? entry.Tool + " · " + reason
            : entry.Tool + " · " + durationText;
        if (isUndone)
        {
            string undoneLabel = UiStrings.Get("History_Undone");
            stateLabel = stateLabel + " · " + undoneLabel;
            metaText = metaText + " · " + undoneLabel;
        }
        DateTimeOffset localTime = entry.Timestamp.ToOffset(nowLocal.Offset);
        string timeText = localTime.ToString("HH:mm:ss", CultureInfo.CurrentCulture);
        string timestampText = localTime.ToString("g", CultureInfo.CurrentCulture);
        string privacy = string.IsNullOrWhiteSpace(entry.PrivacyLevel) ? UiStrings.Get("Privacy_Protected") : entry.PrivacyLevel!;
        string client = ClientDisplayName.From(entry.ClientName, UiStrings.Get("Access_DefaultClient"));

        return new HistoryListItem(
            isDayHeader: false,
            dayHeaderText: string.Empty,
            record: record,
            callId: entry.CallId,
            tool: entry.Tool,
            plainLabel: plainLabel,
            stateLabel: stateLabel,
            iconKey: presentation.IconKey,
            tone: presentation.Tone,
            metaText: metaText,
            timeText: timeText,
            timestampText: timestampText,
            durationText: durationText,
            privacyLevelText: privacy,
            clientNameText: client,
            approvalText: entry.Approval,
            errorCode: entry.ErrorCode,
            formattedArgumentsJson: HistoryPresenter.FormatJson(entry.ArgumentsJson),
            formattedResponseJson: HistoryPresenter.FormatJson(entry.ResponseJson))
        {
            ReasonText = reason,
            UndoNoteText = FeedbackRules.IsUndoConflict(entry.ErrorCode) ? UiStrings.Get(FeedbackRules.UndoNoteKey) : string.Empty,
        };
    }

    // Plain words for every non-success call; the raw error code stays in the details pane only.
    private static string PlainReason(string? errorCode)
    {
        if (string.IsNullOrEmpty(errorCode))
        {
            return string.Empty;
        }

        string? key = FeedbackRules.ReasonKey(errorCode);
        return key is not null ? UiStrings.Get(key) : UiStrings.ErrorLabel(errorCode!);
    }
}

/// <summary>Selects between day-header and call-row templates in the virtualized History list.</summary>
public sealed class HistoryItemTemplateSelector : DataTemplateSelector
{
    /// <summary>Gets or sets the template for day headers.</summary>
    public DataTemplate? DayHeaderTemplate { get; set; }

    /// <summary>Gets or sets the template for audit call rows.</summary>
    public DataTemplate? CallRowTemplate { get; set; }

    /// <inheritdoc />
    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is HistoryListItem h && h.IsDayHeader ? DayHeaderTemplate : CallRowTemplate;
}
