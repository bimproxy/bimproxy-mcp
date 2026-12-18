// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Reports;
using BIMproxy.Revit.UI.Resources;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>One row of the list of the Reports page.</summary>
public sealed class ReportRowItem
{
    private ReportRowItem(ReportRow row, string stateLabel, string iconKey, UiTone tone, string timeText)
    {
        Row = row;
        StateLabel = stateLabel;
        IconKey = iconKey;
        Tone = tone;
        TimeText = timeText;
    }

    /// <summary>Gets the report.</summary>
    public ReportRow Row { get; }

    /// <summary>Gets the report id.</summary>
    public string Id => Row.Id;

    /// <summary>Gets the title, real names restored.</summary>
    public string Title => Row.Title;

    /// <summary>Gets the one-line summary, real names restored.</summary>
    public string Summary => Row.Summary;

    /// <summary>Gets the localized outcome ("Completed", "Failed", "Cancelled").</summary>
    public string StateLabel { get; }

    /// <summary>Gets the icon of the outcome.</summary>
    public string IconKey { get; }

    /// <summary>Gets the colour tone of the outcome.</summary>
    public UiTone Tone { get; }

    /// <summary>Gets the time of the report.</summary>
    public string TimeText { get; }

    /// <summary>Gets the text a screen reader says for the row.</summary>
    public string AccessibleName => Title + ", " + StateLabel + ", " + TimeText;

    /// <summary>Creates the row of a report.</summary>
    public static ReportRowItem From(ReportRow row, System.DateTimeOffset now)
    {
        UiState state = row.Outcome switch
        {
            ReportOutcome.Completed => UiState.Completed,
            ReportOutcome.Failed => UiState.Error,
            _ => UiState.Cancelled,
        };
        StatePresentation presentation = StatePresentationMapper.Describe(state);
        return new ReportRowItem(row, UiStrings.StateLabel(state), presentation.IconKey, presentation.Tone, ReportPresenter.FormatTime(row.At, now, CultureInfo.CurrentCulture));
    }
}
