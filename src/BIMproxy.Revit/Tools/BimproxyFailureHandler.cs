// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Tools;

/// <summary><c>IFailuresPreprocessor</c> installed on every BIMproxy write transaction.</summary>
public sealed class BimproxyFailureHandler : IFailuresPreprocessor
{
    private readonly FailurePolicy _policy;
    private readonly List<RevitFailureRecord> _handledWarnings = new();
    private readonly List<RevitFailureRecord> _blockingFailures = new();
    private readonly HashSet<string> _keptKeys = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance that keeps every warning (ADR 0037 section 1).</summary>
    public BimproxyFailureHandler()
        : this(FailurePolicy.KeepAll)
    {
    }

    /// <summary>Initializes a new instance with the warning policy of the call.</summary>
    public BimproxyFailureHandler(FailurePolicy policy)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    /// <summary>Gets the warnings that stayed in the model and the failures that were resolved, to return to the AI.</summary>
    public IReadOnlyList<RevitFailureRecord> HandledWarnings => _handledWarnings;

    /// <summary>Gets the errors, or the warnings the policy does not keep, that caused rollback.</summary>
    public IReadOnlyList<RevitFailureRecord> BlockingFailures => _blockingFailures;

    /// <summary>Attaches this preprocessor to a started Revit transaction with rollback cleanup enabled.</summary>
    public void AttachTo(Transaction transaction)
    {
        if (transaction is null)
        {
            throw new ArgumentNullException(nameof(transaction));
        }

        FailureHandlingOptions options = transaction.GetFailureHandlingOptions()
            .SetFailuresPreprocessor(this)
            .SetClearAfterRollback(true)
            .SetForcedModalHandling(false);
        transaction.SetFailureHandlingOptions(options);
    }

    /// <inheritdoc />
    public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
    {
        if (failuresAccessor is null)
        {
            return FailureProcessingResult.Continue;
        }

        IList<FailureMessageAccessor> messages = failuresAccessor.GetFailureMessages();
        if (messages.Count == 0)
        {
            return FailureProcessingResult.Continue;
        }

        bool mustRollBack = false;
        bool resolved = false;
        foreach (FailureMessageAccessor message in messages)
        {
            FailureSeverity severity = message.GetSeverity();
            Guid failureId = message.GetFailureDefinitionId().Guid;
            bool isWarning = severity == FailureSeverity.Warning;
            long[] elementIds = CollectElementIds(message);
            string description = message.GetDescriptionText() ?? string.Empty;
            string? failureName = RevitFailureNames.Current.NameOf(failureId);
            var record = new RevitFailureRecord(failureId, severity.ToString(), description, elementIds, failureName);

            if (FailureClassifier.Classify(isWarning, failureName, _policy) == FailureAction.KeepWarning)
            {
                // Recorded, then deleted: a left-over warning opens Revit's modal warning dialog and blocks the next call.
                // Revit may call this preprocessor again for the same warning.
                if (_keptKeys.Add(failureId.ToString("N") + ":" + string.Join(",", elementIds)))
                {
                    _handledWarnings.Add(record with { Kept = true });
                }

                failuresAccessor.DeleteWarning(message);
            }
            else if (!isWarning && message.HasResolutionOfType(FailureResolutionType.DetachElements))
            {
                // "Elements can't stay joined" (moving or rotating a joined wall): the dialog of Revit offers to unjoin them,
                // which is what the user asked for.
                message.SetCurrentResolutionType(FailureResolutionType.DetachElements);
                failuresAccessor.ResolveFailure(message);
                _handledWarnings.Add(record with { Description = description + " (elements unjoined)" });
                resolved = true;
            }
            else
            {
                _blockingFailures.Add(record);
                mustRollBack = true;
            }
        }

        if (mustRollBack)
        {
            return FailureProcessingResult.ProceedWithRollBack;
        }

        return resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
    }

    private static long[] CollectElementIds(FailureMessageAccessor message)
    {
        var ids = new SortedSet<long>();
        foreach (ElementId id in message.GetFailingElementIds())
        {
            if (id is not null && id != ElementId.InvalidElementId)
            {
                _ = ids.Add(RevitElements.ToInt64(id));
            }
        }

        foreach (ElementId id in message.GetAdditionalElementIds())
        {
            if (id is not null && id != ElementId.InvalidElementId)
            {
                _ = ids.Add(RevitElements.ToInt64(id));
            }
        }

        return ids.ToArray();
    }
}
