// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace BIMproxy.Revit.Expert;

/// <summary>
/// Keeps Revit's failure dialogs away from a script: while a script runs, the warnings of its own transactions are deleted (and counted) and
/// a transaction with an error is rolled back, instead of a modal dialog waiting for the user. Active only during the script, on Revit's main
/// thread (<c>Application.FailuresProcessing</c>, since Revit 2010).
/// </summary>
internal sealed class ScriptFailureGuard : IDisposable
{
    private readonly Application _application;
    private bool _disposed;

    /// <summary>Initializes a new instance and subscribes to the failures of the document.</summary>
    /// <param name="application">Revit application.</param>
    public ScriptFailureGuard(Application application)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _application.FailuresProcessing += OnFailuresProcessing;
    }

    /// <summary>Gets the number of warnings deleted.</summary>
    public int WarningsDeleted { get; private set; }

    /// <summary>Gets the number of transactions rolled back because of an error.</summary>
    public int ErrorsRolledBack { get; private set; }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _application.FailuresProcessing -= OnFailuresProcessing;
    }

    private void OnFailuresProcessing(object? sender, FailuresProcessingEventArgs e)
    {
        FailuresAccessor accessor = e.GetFailuresAccessor();
        bool blocking = false;
        foreach (FailureMessageAccessor message in accessor.GetFailureMessages())
        {
            if (message.GetSeverity() == FailureSeverity.Warning)
            {
                accessor.DeleteWarning(message);
                WarningsDeleted++;
            }
            else
            {
                blocking = true;
            }
        }

        if (blocking)
        {
            ErrorsRolledBack++;

            // FailuresAccessor.Get/SetFailureHandlingOptions and FailureHandlingOptions.SetClearAfterRollback: since Revit 2011. Rolling back
            // without clearing the errors would still show them to the user in a dialog.
            accessor.SetFailureHandlingOptions(accessor.GetFailureHandlingOptions().SetClearAfterRollback(true));
            e.SetProcessingResult(FailureProcessingResult.ProceedWithRollBack);
        }
        else
        {
            e.SetProcessingResult(FailureProcessingResult.Continue);
        }
    }
}
