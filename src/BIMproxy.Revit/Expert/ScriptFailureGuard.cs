// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Expert;

/// <summary>A Revit failure raised while a script ran, and what was done about it.</summary>
/// <param name="Failure">The failure, with its name from the table of <c>BuiltInFailures</c></param>
/// <param name="RolledBack">True when the transaction was cancelled; false for a warning left in the model</param>
internal sealed record ScriptFailureEntry(RevitFailureRecord Failure, bool RolledBack);

/// <summary>
/// Handles the failures of the transactions a script opens (ADR 0037 section 3): a warning stays in the model and is reported, an
/// error rolls the transaction back and is reported, and the policy of the call can roll back on a warning too. No dialog is shown.
/// </summary>
internal sealed class ScriptFailureGuard : IDisposable
{
    private const int MaxRecorded = 500;

    private readonly Application _application;
    private readonly FailurePolicy _policy;
    private readonly List<ScriptFailureEntry> _failures = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Initializes a new instance and subscribes to the failures of Revit.</summary>
    public ScriptFailureGuard(Application application, FailurePolicy policy)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _application.FailuresProcessing += OnFailuresProcessing;
    }

    /// <summary>Gets the failures raised, in order, at most <see cref="MaxRecorded"/>.</summary>
    public IReadOnlyList<ScriptFailureEntry> Failures => _failures;

    /// <summary>Gets the number of failures not recorded because the list was full.</summary>
    public int Dropped { get; private set; }

    /// <summary>Gets the number of transactions rolled back.</summary>
    public int TransactionsRolledBack { get; private set; }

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
        var found = new List<(FailureMessageAccessor Message, RevitFailureRecord Record, bool Keep)>();
        bool rollBack = false;
        foreach (FailureMessageAccessor message in accessor.GetFailureMessages())
        {
            FailureSeverity severity = message.GetSeverity();
            Guid id = message.GetFailureDefinitionId().Guid;
            string? name = RevitFailureNames.Current.NameOf(id);
            bool keep = FailureClassifier.Classify(severity == FailureSeverity.Warning, name, _policy) == FailureAction.KeepWarning;
            rollBack |= !keep;
            found.Add((message, new RevitFailureRecord(id, severity.ToString(), message.GetDescriptionText() ?? string.Empty, ElementIdsOf(message), name), keep));
        }

        foreach ((FailureMessageAccessor message, RevitFailureRecord record, bool keep) in found)
        {
            // Everything of one pass shares the fate of its transaction: a kept warning of a rolled back transaction is not in the model.
            Record(record with { Kept = keep && !rollBack }, rolledBack: rollBack);
            if (keep && !rollBack)
            {
                // A warning left in the list opens Revit's modal warning dialog and blocks the next call (ADR 0037 section 1).
                accessor.DeleteWarning(message);
            }
        }

        if (rollBack)
        {
            TransactionsRolledBack++;

            // Rolling back without clearing the errors would still show them to the user in a dialog.
            accessor.SetFailureHandlingOptions(accessor.GetFailureHandlingOptions().SetClearAfterRollback(true));
            e.SetProcessingResult(FailureProcessingResult.ProceedWithRollBack);
        }
        else
        {
            e.SetProcessingResult(FailureProcessingResult.Continue);
        }
    }

    private void Record(RevitFailureRecord record, bool rolledBack)
    {
        // Revit may raise the same warning again at the next pass of one transaction.
        string key = record.FailureId.ToString("N") + ":" + string.Join(",", record.ElementIds) + ":" + (rolledBack ? "r" : "k");
        if (!_seen.Add(key))
        {
            return;
        }

        if (_failures.Count >= MaxRecorded)
        {
            Dropped++;
            return;
        }

        _failures.Add(new ScriptFailureEntry(record, rolledBack));
    }

    private static long[] ElementIdsOf(FailureMessageAccessor message) =>
        message.GetFailingElementIds().Concat(message.GetAdditionalElementIds())
            .Where(static id => id is not null && id != ElementId.InvalidElementId)
            .Select(static id => RevitElements.ToInt64(id))
            .Distinct()
            .OrderBy(static id => id)
            .ToArray();
}
