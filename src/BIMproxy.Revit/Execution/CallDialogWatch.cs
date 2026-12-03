// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Expert;

namespace BIMproxy.Revit.Execution;

/// <summary>
/// Scoped <c>UIApplication.DialogBoxShowing</c> observer active only while a BIMproxy write call is executing
/// (docs/adr/0020-write-pipeline.md §5). By default it never answers or dismisses any dialog: it records that a dialog appeared
/// so the write rolls back and fails cleanly with <c>revit_dialog_open</c>. Only when the user chose "With my rules" or "As the AI
/// decides" in the BIMproxy settings (ADR 0027 §3), a dialog that matches an answer is answered; any other one is left alone as before.
/// Outside BIMproxy calls, unsubscribed.
/// </summary>
public sealed class CallDialogWatch : IDisposable
{
    private readonly UIApplication _uiApplication;
    private readonly DialogCallScope? _answers;
    private bool _disposed;

    /// <summary>Initializes a new instance and subscribes to <c>UIApplication.DialogBoxShowing</c>.</summary>
    /// <param name="uiApplication">Revit UI application (main thread only).</param>
    /// <param name="answers">The dialog answers the user allowed for this call, or null (the default: no dialog is answered).</param>
    public CallDialogWatch(UIApplication uiApplication, DialogCallScope? answers = null)
    {
        _uiApplication = uiApplication ?? throw new ArgumentNullException(nameof(uiApplication));
        _answers = answers;
        _uiApplication.DialogBoxShowing += OnDialogBoxShowing;
    }

    /// <summary>Gets a value indicating whether Revit raised a dialog during this call.</summary>
    public bool DialogShown { get; private set; }

    /// <summary>Gets the technical dialog identifier of the first dialog observed, or null if none.</summary>
    public string? DialogId { get; private set; }

    /// <summary>Throws a structured <c>revit_dialog_open</c> exception if a dialog appeared during the call.</summary>
    public void ThrowIfDialogShown()
    {
        if (!DialogShown)
        {
            return;
        }

        throw new BimproxyException(
            ErrorCodes.RevitDialogOpen,
            "Revit displayed a dialog during the write operation; the change was rolled back and the dialog was left for the user.",
            "Ask the user to inspect and dismiss the dialog in Revit, then retry.",
            ErrorDetails.Technical(("dialogId", DialogId ?? "UnknownDialog")));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _uiApplication.DialogBoxShowing -= OnDialogBoxShowing;
    }

    private void OnDialogBoxShowing(object? sender, DialogBoxShowingEventArgs e)
    {
        // Unknown dialogs are never dismissed blindly (ADR 0020 §5): only a dialog that matches an answer the USER allowed is answered.
        // The message is read for matching and for the journal (anonymized there); it is never kept here nor sent anywhere.
        if (_answers is not null)
        {
            string? message = e switch
            {
                TaskDialogShowingEventArgs task => task.Message,
                MessageBoxShowingEventArgs box => box.Message,
                _ => null,
            };

            // OverrideResult(int): since Revit 2010; returns false when the result code does not fit the buttons of the dialog.
            if (_answers.TryAnswer(e.DialogId, message, out int result) && e.OverrideResult(result))
            {
                return;
            }
        }

        // Record only technical dialog identifiers, never e.Message (may contain model text).
        if (!DialogShown)
        {
            DialogShown = true;
            DialogId = !string.IsNullOrWhiteSpace(e.DialogId)
                ? e.DialogId
                : e switch
                {
                    MessageBoxShowingEventArgs => "MessageBox",
                    TaskDialogShowingEventArgs => "TaskDialog",
                    _ => "UnknownDialog",
                };
        }
    }
}
