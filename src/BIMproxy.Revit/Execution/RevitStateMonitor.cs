// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using BIMproxy.Core.Execution;
using BIMproxy.Revit.Documents;

namespace BIMproxy.Revit.Execution;

/// <summary>
/// Observes Revit UI and document lifecycle events to track blocking states (modal dialogs, options dialog,
/// worksharing synchronization). Never dismisses or answers any dialog and never polls on Revit's main thread.
/// Must be created in a Revit API context (<c>OnStartup</c>) and disposed in <c>OnShutdown</c>.
/// </summary>
public sealed class RevitStateMonitor : IDisposable
{
    /// <summary>Technical dialog identifier recorded when Revit opens the Options dialog.</summary>
    public const string OptionsDialogId = "Dialog_Revit_Options";

    private readonly UIControlledApplication _uiApplication;
    private readonly ControlledApplication _application;
    private readonly RevitStateTracker _tracker = new();

    /// <summary>Initializes a new instance and subscribes to Revit events. Revit API context only.</summary>
    /// <param name="uiApplication">Revit UI controlled application.</param>
    public RevitStateMonitor(UIControlledApplication uiApplication)
    {
        _uiApplication = uiApplication ?? throw new ArgumentNullException(nameof(uiApplication));
        _application = uiApplication.ControlledApplication;

        _uiApplication.DialogBoxShowing += OnDialogBoxShowing;
        _uiApplication.DisplayingOptionsDialog += OnDisplayingOptionsDialog;
        _uiApplication.Idling += OnIdling;

        _application.DocumentSynchronizingWithCentral += OnDocumentSynchronizingWithCentral;
        _application.DocumentSynchronizedWithCentral += OnDocumentSynchronizedWithCentral;
        _application.DocumentReloadingLatest += OnDocumentReloadingLatest;
        _application.DocumentReloadedLatest += OnDocumentReloadedLatest;
        _application.DocumentClosing += OnDocumentClosing;
    }

    /// <summary>Returns an immutable, thread-safe snapshot of the observed Revit state.</summary>
    /// <returns>The snapshot.</returns>
    public RevitStateSnapshot Snapshot() => _tracker.Snapshot();

    /// <summary>Returns whether the given document is currently synchronizing with central.</summary>
    /// <param name="documentId">Opaque document id.</param>
    /// <returns>True when synchronizing.</returns>
    public bool IsDocumentSynchronizing(string documentId) => _tracker.IsDocumentSynchronizing(documentId);

    /// <summary>Called by the execution queue when Revit invokes <c>ExternalEvent.Execute</c>, proving no modal dialog is blocking.</summary>
    internal void OnRevitAvailable()
    {
        if (_tracker.HasActiveDialog)
        {
            _tracker.ClearDialog();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _uiApplication.DialogBoxShowing -= OnDialogBoxShowing;
        _uiApplication.DisplayingOptionsDialog -= OnDisplayingOptionsDialog;
        _uiApplication.Idling -= OnIdling;

        _application.DocumentSynchronizingWithCentral -= OnDocumentSynchronizingWithCentral;
        _application.DocumentSynchronizedWithCentral -= OnDocumentSynchronizedWithCentral;
        _application.DocumentReloadingLatest -= OnDocumentReloadingLatest;
        _application.DocumentReloadedLatest -= OnDocumentReloadedLatest;
        _application.DocumentClosing -= OnDocumentClosing;
    }

    private void OnDialogBoxShowing(object? sender, DialogBoxShowingEventArgs e)
    {
        // Never call e.OverrideResult: BIMproxy never closes or answers a user dialog automatically.
        // Never read e.Message (could contain model text): record only technical identifiers.
        string fallback = e switch
        {
            MessageBoxShowingEventArgs => "MessageBox",
            TaskDialogShowingEventArgs => "TaskDialog",
            _ => "UnknownDialog",
        };
        _tracker.RecordDialog(e.DialogId, fallback);
    }

    private void OnDisplayingOptionsDialog(object? sender, DisplayingOptionsDialogEventArgs e) =>
        _tracker.RecordDialog(OptionsDialogId, OptionsDialogId);

    private void OnIdling(object? sender, IdlingEventArgs e)
    {
        // Never call e.SetRaiseWithoutDelay(): keep Idling at Revit's default frequency and O(1).
        if (_tracker.HasActiveDialog)
        {
            _tracker.ClearDialog();
        }
    }

    private void OnDocumentSynchronizingWithCentral(object? sender, DocumentSynchronizingWithCentralEventArgs e) =>
        MarkSynchronizing(e.Document, active: true);

    private void OnDocumentSynchronizedWithCentral(object? sender, DocumentSynchronizedWithCentralEventArgs e) =>
        MarkSynchronizing(e.Document, active: false);

    private void OnDocumentReloadingLatest(object? sender, DocumentReloadingLatestEventArgs e) =>
        MarkSynchronizing(e.Document, active: true);

    private void OnDocumentReloadedLatest(object? sender, DocumentReloadedLatestEventArgs e) =>
        MarkSynchronizing(e.Document, active: false);

    private void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        Document? document = e.Document;
        if (document is null || document.IsLinked)
        {
            return;
        }

        _tracker.ClearDocument(DocumentResolver.GetId(document));
    }

    private void MarkSynchronizing(Document? document, bool active)
    {
        if (document is null || document.IsLinked)
        {
            return;
        }

        string id = DocumentResolver.GetId(document);
        if (active)
        {
            _tracker.BeginSynchronizing(id);
        }
        else
        {
            _tracker.EndSynchronizing(id);
        }
    }
}
