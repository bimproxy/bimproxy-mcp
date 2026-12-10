// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Writes;

/// <summary>Decision taken by <see cref="FailureClassifier"/> for one Revit failure message.</summary>
public enum FailureAction
{
    /// <summary>Harmless allow-listed warning: delete the warning and return it to the AI as <c>revit_warning</c>.</summary>
    DeleteAndWarn,

    /// <summary>Unknown warning or any error: roll back the transaction and fail with <c>revit_failure</c>.</summary>
    RollBackAndFail,
}

/// <summary>Structured record of one Revit failure or warning captured during a write transaction.</summary>
/// <param name="FailureId">Revit <c>FailureDefinitionId.Guid</c>.</param>
/// <param name="Severity">Revit severity name (for example <c>Warning</c> or <c>Error</c>).</param>
/// <param name="Description">Failure description from Revit (free text, it may embed model names; filtered through egress before returning to AI).</param>
/// <param name="ElementIds">64-bit ids of failing and additional elements, sorted ascending and deduplicated.</param>
public sealed record RevitFailureRecord(
    Guid FailureId,
    string Severity,
    string Description,
    IReadOnlyList<long> ElementIds);

/// <summary>
/// Pure classification and formatting logic for Revit transaction failures (docs/adr/0020-write-pipeline.md §5).
/// Classifies strictly by <c>FailureDefinitionId</c> GUID and severity, never by localized message text (ADR 0017).
/// </summary>
public sealed class FailureClassifier
{
    /// <summary>Warning code returned to the AI for allow-listed Revit warnings.</summary>
    public const string RevitWarningCode = "revit_warning";

    private readonly HashSet<Guid> _allowedWarningIds;

    /// <summary>Initializes a new instance with the given allow-list of harmless warning GUIDs.</summary>
    /// <param name="allowedWarningIds">Revit <c>FailureDefinitionId.Guid</c> values permitted to be deleted when severity is Warning.</param>
    public FailureClassifier(IEnumerable<Guid> allowedWarningIds)
    {
        if (allowedWarningIds is null)
        {
            throw new ArgumentNullException(nameof(allowedWarningIds));
        }

        _allowedWarningIds = new HashSet<Guid>(allowedWarningIds);
    }

    /// <summary>Gets the count of allow-listed warning identifiers.</summary>
    public int AllowedCount => _allowedWarningIds.Count;

    /// <summary>Classifies one Revit failure message by its stable GUID and whether its severity is Warning.</summary>
    /// <param name="failureId">Revit <c>FailureDefinitionId.Guid</c>.</param>
    /// <param name="isWarning">True only when Revit severity is <c>FailureSeverity.Warning</c>.</param>
    /// <returns>The action to take.</returns>
    public FailureAction Classify(Guid failureId, bool isWarning) =>
        isWarning && _allowedWarningIds.Contains(failureId)
            ? FailureAction.DeleteAndWarn
            : FailureAction.RollBackAndFail;

    /// <summary>Formats an already-egress-filtered Revit warning message for <see cref="ToolWarning"/>.</summary>
    /// <param name="filteredDescription">Failure description filtered through <see cref="Privacy.EgressFilter.FilterFreeText"/>.</param>
    /// <param name="elementIds">64-bit ids of affected elements.</param>
    /// <returns>The warning message.</returns>
    public static string FormatWarningMessage(string filteredDescription, IReadOnlyList<long> elementIds)
    {
        string description = string.IsNullOrWhiteSpace(filteredDescription)
            ? "Revit reported an allow-listed warning."
            : filteredDescription.Trim();

        if (elementIds is null || elementIds.Count == 0)
        {
            return description;
        }

        string ids = string.Join(", ", elementIds.Select(static id => id.ToString(CultureInfo.InvariantCulture)));
        return description + " (elements: " + ids + ")";
    }

    /// <summary>
    /// Builds the exception for blocking failures, mapping Revit's own refusal of an element borrowed by another user (or out of date)
    /// to <c>element_owned_by_other</c>, the same error the check before the change raises.
    /// </summary>
    /// <param name="blockingFailures">Blocking failures that caused rollback.</param>
    /// <param name="ownedByOtherFailureIds">Failure definition GUIDs meaning "owned by another user".</param>
    /// <param name="outOfDateFailureIds">Failure definition GUIDs meaning "out of date, reload latest".</param>
    /// <returns>The ownership exception when any failure matches (owned by other wins), otherwise the <c>revit_failure</c> exception.</returns>
    public static BimproxyException CreateBlockingException(
        IReadOnlyList<RevitFailureRecord> blockingFailures,
        IReadOnlyCollection<Guid> ownedByOtherFailureIds,
        IReadOnlyCollection<Guid> outOfDateFailureIds)
    {
        if (blockingFailures is null || blockingFailures.Count == 0)
        {
            return CreateBlockingException(blockingFailures!);
        }

        RevitFailureRecord[] owned = blockingFailures.Where(f => ownedByOtherFailureIds.Contains(f.FailureId)).ToArray();
        if (owned.Length > 0)
        {
            return ElementOwnership.CreateException(owned, isOutOfDate: false);
        }

        RevitFailureRecord[] stale = blockingFailures.Where(f => outOfDateFailureIds.Contains(f.FailureId)).ToArray();
        return stale.Length > 0
            ? ElementOwnership.CreateException(stale, isOutOfDate: true)
            : CreateBlockingException(blockingFailures);
    }

    /// <summary>Builds the structured <see cref="BimproxyException"/> (<c>revit_failure</c>) for one or more blocking failures.</summary>
    /// <param name="blockingFailures">Blocking failures that caused rollback.</param>
    /// <returns>The structured exception; the failure description is stored as <see cref="DataClass.FreeText"/> model text (it may embed element names) so egress filters them.</returns>
    public static BimproxyException CreateBlockingException(IReadOnlyList<RevitFailureRecord> blockingFailures)
    {
        if (blockingFailures is null || blockingFailures.Count == 0)
        {
            return new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit rolled back the write transaction due to a blocking failure.",
                "Check the model constraints and request arguments, then retry.");
        }

        RevitFailureRecord primary = blockingFailures[0];
        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal)
        {
            ["failureId"] = new(primary.FailureId.ToString("D"), false, DataClass.Technical),
            ["severity"] = new(primary.Severity, false, DataClass.Technical),
            ["description"] = new(primary.Description ?? string.Empty, false, DataClass.FreeText),
            ["failureCount"] = new(blockingFailures.Count.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical),
        };

        if (primary.ElementIds.Count > 0)
        {
            string ids = string.Join(", ", primary.ElementIds.Select(static id => id.ToString(CultureInfo.InvariantCulture)));
            details["elementIds"] = new(ids, false, DataClass.Technical);
        }

        return new BimproxyException(
            ErrorCodes.RevitFailure,
            "Revit rolled back the change due to a blocking failure or unhandled warning.",
            "Inspect 'details.description' and 'details.elementIds', adjust the geometry, constraints or references, and retry.",
            details);
    }
}
