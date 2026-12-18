// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Expert;

/// <summary>A Revit dialog BIMproxy answers itself, and the note the call returns about it.</summary>
public sealed record KnownDialogAnswer(string DialogId, string Button, int ResultCode, string WarningCode, string Note);

/// <summary>
/// Revit dialogs with one answer that always does exactly what the call asked, answered whatever the dialog settings.
/// Every other dialog keeps the safe default: the call is rolled back and the dialog is left for the user.
/// </summary>
public static class KnownDialogs
{
    /// <summary>Revit asks it when a plan view is renamed while its name matched its level's name.</summary>
    public const string PlanViewRename = "TaskDialog_Confirm_Plan_View_Rename";

    private static readonly Dictionary<string, KnownDialogAnswer> Answers = new(StringComparer.Ordinal)
    {
        // "No": the call renames the view only; the level and its other views keep their names.
        [PlanViewRename] = Create(
            PlanViewRename,
            "no",
            "level_name_kept",
            "Only the plan views were renamed: their levels and the levels' other views kept their names."),
    };

    /// <summary>Finds the built-in answer of a dialog, matched on its exact id; null when it has none.</summary>
    public static KnownDialogAnswer? Find(string? dialogId) =>
        dialogId is not null && Answers.TryGetValue(dialogId, out KnownDialogAnswer? answer) ? answer : null;

    private static KnownDialogAnswer Create(string dialogId, string button, string warningCode, string note) =>
        DialogButtons.TryGetResultCode(button, out int code)
            ? new KnownDialogAnswer(dialogId, button, code, warningCode, note)
            : throw new InvalidOperationException("Unknown dialog button: " + button);
}
