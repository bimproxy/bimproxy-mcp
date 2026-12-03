// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>
/// <c>IFailuresPreprocessor</c> of <c>preview_change_impact</c>: collects every warning and error Revit raises while the previewed
/// change is tried, so that no dialog is shown. Warnings are deleted (the change goes on); an error that Revit resolves by unjoining
/// elements is resolved the way <see cref="BIMproxy.Revit.Tools.BimproxyFailureHandler"/> does, so the preview matches the real write; any other
/// error stops the change (the transaction is rolled back, which the preview reports as "not applicable").
/// </summary>
internal sealed class ImpactFailureCollector : IFailuresPreprocessor
{
    private readonly List<RevitFailureRecord> _failures = new();

    /// <summary>Gets the failures collected, warnings and errors.</summary>
    public IReadOnlyList<RevitFailureRecord> Failures => _failures;

    /// <summary>Gets a value indicating whether an error that cannot be resolved was raised.</summary>
    public bool Blocked { get; private set; }

    /// <summary>Attaches the collector to a started transaction.</summary>
    /// <param name="transaction">Started transaction.</param>
    public void AttachTo(Transaction transaction)
    {
        FailureHandlingOptions options = transaction.GetFailureHandlingOptions()
            .SetFailuresPreprocessor(this)
            .SetClearAfterRollback(true);
        transaction.SetFailureHandlingOptions(options);
    }

    /// <inheritdoc />
    public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
    {
        if (failuresAccessor is null)
        {
            return FailureProcessingResult.Continue;
        }

        bool stop = false;
        bool resolved = false;
        foreach (FailureMessageAccessor message in failuresAccessor.GetFailureMessages())
        {
            FailureSeverity severity = message.GetSeverity();
            string description = message.GetDescriptionText() ?? string.Empty;
            long[] ids = Ids(message);
            if (severity == FailureSeverity.Warning)
            {
                _failures.Add(new RevitFailureRecord(message.GetFailureDefinitionId().Guid, "Warning", description, ids));
                failuresAccessor.DeleteWarning(message);
            }
            else if (message.HasResolutionOfType(FailureResolutionType.DetachElements))
            {
                // FailureMessageAccessor.HasResolutionOfType, SetCurrentResolutionType, FailuresAccessor.ResolveFailure: since Revit 2011.
                _failures.Add(new RevitFailureRecord(message.GetFailureDefinitionId().Guid, "Resolved", description + " (elements would be unjoined)", ids));
                message.SetCurrentResolutionType(FailureResolutionType.DetachElements);
                failuresAccessor.ResolveFailure(message);
                resolved = true;
            }
            else
            {
                _failures.Add(new RevitFailureRecord(message.GetFailureDefinitionId().Guid, "Error", description, ids));
                stop = true;
            }
        }

        if (stop)
        {
            Blocked = true;
            return FailureProcessingResult.ProceedWithRollBack;
        }

        return resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
    }

    private static long[] Ids(FailureMessageAccessor message)
    {
        var ids = new SortedSet<long>();
        foreach (ElementId id in message.GetFailingElementIds().Concat(message.GetAdditionalElementIds()))
        {
            if (id is not null && id != ElementId.InvalidElementId)
            {
                _ = ids.Add(RevitElements.ToInt64(id));
            }
        }

        return ids.ToArray();
    }
}
