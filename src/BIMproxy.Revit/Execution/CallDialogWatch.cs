// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Expert;

namespace BIMproxy.Revit.Execution;

/// <summary>
/// Scoped <c>UIApplication.DialogBoxShowing</c> observer active only while a BIMproxy write call is executing
/// (docs/adr/0020-write-pipeline.md §5).
/// </summary>
public sealed class CallDialogWatch : IDisposable
{
    private readonly UIApplication _uiApplication;
    private readonly DialogCallScope? _answers;
    private readonly List<KnownDialogAnswer> _knownAnswers = [];
    private bool _disposed;

    /// <summary>Initializes a new instance and subscribes to <c>UIApplication.DialogBoxShowing</c>.</summary>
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

    /// <summary>Gets the built-in answers given during this call, each once.</summary>
    public IReadOnlyList<KnownDialogAnswer> KnownAnswers => _knownAnswers;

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
        // Unknown dialogs are never dismissed blindly (ADR 0020 §5): only a dialog that matches an answer the USER allowed, or a
        // known dialog, is answered.
        if (_answers is not null)
        {
            string? message = e switch
            {
                TaskDialogShowingEventArgs task => task.Message,
                MessageBoxShowingEventArgs box => box.Message,
                _ => null,
            };

            if (_answers.TryAnswer(e.DialogId, message, out int result) && e.OverrideResult(result))
            {
                return;
            }
        }

        // Dialogs whose one answer always does what the call asked (KnownDialogs).
        if (KnownDialogs.Find(e.DialogId) is { } known && e.OverrideResult(known.ResultCode))
        {
            if (!_knownAnswers.Contains(known))
            {
                _knownAnswers.Add(known);
            }

            return;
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
