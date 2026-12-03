// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Tools;

/// <summary>
/// <c>IFailuresPreprocessor</c> installed on every BIMproxy write transaction (docs/adr/0020-write-pipeline.md §5).
/// Deletes only allow-listed harmless warnings (identified by <c>BuiltInFailures</c> <c>FailureDefinitionId</c>,
/// never by localized message text) and rolls back cleanly on any other warning or error.
/// </summary>
public sealed class BimproxyFailureHandler : IFailuresPreprocessor
{
    private static readonly FailureClassifier DefaultClassifier = new(BuildAllowList());

    private readonly FailureClassifier _classifier;
    private readonly List<RevitFailureRecord> _handledWarnings = new();
    private readonly List<RevitFailureRecord> _blockingFailures = new();

    /// <summary>Initializes a new instance using the documented default allow-list (<c>docs/write-failures.md</c>).</summary>
    public BimproxyFailureHandler()
        : this(DefaultClassifier)
    {
    }

    /// <summary>Initializes a new instance with an explicit classifier.</summary>
    /// <param name="classifier">Failure classifier.</param>
    public BimproxyFailureHandler(FailureClassifier classifier)
    {
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
    }

    /// <summary>Gets the allow-listed warnings that were deleted and should be returned to the AI.</summary>
    public IReadOnlyList<RevitFailureRecord> HandledWarnings => _handledWarnings;

    /// <summary>Gets the blocking errors or non-allow-listed warnings that caused rollback.</summary>
    public IReadOnlyList<RevitFailureRecord> BlockingFailures => _blockingFailures;

    /// <summary>Attaches this preprocessor to a started Revit transaction with rollback cleanup enabled.</summary>
    /// <param name="transaction">Started Revit transaction.</param>
    public void AttachTo(Transaction transaction)
    {
        if (transaction is null)
        {
            throw new ArgumentNullException(nameof(transaction));
        }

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
            var record = new RevitFailureRecord(failureId, severity.ToString(), description, elementIds);

            if (_classifier.Classify(failureId, isWarning) == FailureAction.DeleteAndWarn)
            {
                failuresAccessor.DeleteWarning(message);
                _handledWarnings.Add(record);
            }
            else if (!isWarning && message.HasResolutionOfType(FailureResolutionType.DetachElements))
            {
                // "Elements can't stay joined" (moving or rotating a joined wall): the dialog of Revit offers to unjoin
                // them, which is what the user asked for. The same resolution is applied and reported as a warning,
                // instead of rolling back or leaving a dialog open (ADR 0025).
                // FailureMessageAccessor.HasResolutionOfType, SetCurrentResolutionType, FailuresAccessor.ResolveFailure:
                // since Revit 2011.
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

    /// <summary>Returns the exact allow-list documented in <c>docs/write-failures.md</c>.</summary>
    private static IReadOnlyList<Guid> BuildAllowList() =>
    [
        // Duplicate instances in the same place
        BuiltInFailures.OverlapFailures.DuplicateInstances.Guid,

        // Wall joins and overlapping walls
        BuiltInFailures.OverlapFailures.WallsOverlap.Guid,
        BuiltInFailures.JoinElementsFailures.CannotJoinElementsWarn.Guid,
        BuiltInFailures.JoinElementsFailures.JoiningDisjointWarn.Guid,

        // Room separation line overlaps
        BuiltInFailures.OverlapFailures.RoomSeparationLinesOverlap.Guid,
        BuiltInFailures.OverlapFailures.WallRoomSeparationOverlap.Guid,

        // Duplicate values such as two doors with the same Mark (Revit only warns; qa_check finds them)
        BuiltInFailures.GeneralFailures.DuplicateValue.Guid,

        // Room no longer enclosed (a wall stops bounding it, or is moved/removed): the room stays, unplaced area only
        BuiltInFailures.RoomFailures.RoomNotEnclosed.Guid,

        // Elements slightly off axis
        BuiltInFailures.InaccurateFailures.InaccurateWall.Guid,
        BuiltInFailures.InaccurateFailures.InaccurateLine.Guid,
        BuiltInFailures.InaccurateFailures.InaccurateSketchLine.Guid,
        BuiltInFailures.InaccurateFailures.InaccurateGrid.Guid,
        BuiltInFailures.InaccurateFailures.InaccurateLevel.Guid,
        BuiltInFailures.InaccurateFailures.InaccurateRoomSeparation.Guid,
        BuiltInFailures.InaccurateFailures.InaccurateRefPlane.Guid,
        BuiltInFailures.InaccurateFailures.InaccurateCurveBasedFamily.Guid,
        BuiltInFailures.InaccurateFailures.InaccurateBeamOrBrace.Guid,
    ];
}
