// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>
/// What the History list calls a finished call. The list only holds finished calls, so no label of it may be
/// the in-progress one ("Updating parameters"): a completed call says what was done, any other says it was not
/// done.
/// </summary>
public static class HistoryLabelRules
{
    /// <summary>
    /// Resource key of the format that marks a finished call which did not complete (refused, cancelled, adjusted).
    /// </summary>
    public const string NotDoneFormatKey = "History_NotDoneFormat";

    /// <summary>Resource key of the format that marks a call that failed.</summary>
    public const string FailedFormatKey = "History_FailedFormat";

    /// <summary>Gets the label of a finished call.</summary>
    public static string PlainLabel(UiState state, bool isFailure, string pastLabel, string notDoneFormat, string failedFormat)
    {
        if (pastLabel is null)
        {
            throw new ArgumentNullException(nameof(pastLabel));
        }

        if (notDoneFormat is null)
        {
            throw new ArgumentNullException(nameof(notDoneFormat));
        }

        if (failedFormat is null)
        {
            throw new ArgumentNullException(nameof(failedFormat));
        }

        if (state == UiState.Completed)
        {
            return pastLabel;
        }

        return string.Format(System.Globalization.CultureInfo.CurrentCulture, isFailure ? failedFormat : notDoneFormat, pastLabel);
    }
}
