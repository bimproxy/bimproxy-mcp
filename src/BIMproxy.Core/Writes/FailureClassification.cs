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
    /// <summary>Warning that stays in the model: the write goes on and the AI gets it as <c>revit_warning</c>.</summary>
    KeepWarning,

    /// <summary>Any error, or a warning the policy does not keep: roll back the transaction and fail with <c>revit_failure</c>.</summary>
    RollBackAndFail,
}

/// <summary>Structured record of one Revit failure or warning captured during a write transaction.</summary>
/// <param name="FailureId">Revit <c>FailureDefinitionId.Guid</c>.</param>
/// <param name="Severity">Revit severity name (for example <c>Warning</c> or <c>Error</c>).</param>
/// <param name="Description">
/// Failure description from Revit (free text, it may embed model names; filtered through egress before returning to
/// AI).
/// </param>
/// <param name="ElementIds">64-bit ids of failing and additional elements, sorted ascending and deduplicated.</param>
/// <param name="FailureName">Name of the failure (<c>Class.Member</c> of <c>BuiltInFailures</c>), or null when it has none.</param>
/// <param name="Kept">True for a warning left in the model.</param>
public sealed record RevitFailureRecord(
    Guid FailureId,
    string Severity,
    string Description,
    IReadOnlyList<long> ElementIds,
    string? FailureName = null,
    bool Kept = false);

/// <summary>Pure classification and formatting logic for Revit transaction failures.</summary>
public static class FailureClassifier
{
    /// <summary>Warning code returned to the AI for Revit warnings.</summary>
    public const string RevitWarningCode = "revit_warning";

    /// <summary>Classifies one Revit failure message: an error always rolls back, a warning follows the policy.</summary>
    public static FailureAction Classify(bool isWarning, string? failureName, FailurePolicy policy)
    {
        if (policy is null)
        {
            throw new ArgumentNullException(nameof(policy));
        }

        return isWarning && policy.KeepsWarning(failureName)
            ? FailureAction.KeepWarning
            : FailureAction.RollBackAndFail;
    }

    /// <summary>Formats an already-egress-filtered Revit warning message for <see cref="ToolWarning"/>.</summary>
    public static string FormatWarningMessage(string filteredDescription, IReadOnlyList<long> elementIds)
    {
        string description = string.IsNullOrWhiteSpace(filteredDescription)
            ? "Revit reported a warning."
            : filteredDescription.Trim();

        if (elementIds is null || elementIds.Count == 0)
        {
            return description;
        }

        string ids = string.Join(", ", elementIds.Select(static id => id.ToString(CultureInfo.InvariantCulture)));
        return description + " (elements: " + ids + ")";
    }

    /// <summary>
    /// Builds the exception for blocking failures, mapping Revit's own refusal of an element borrowed by another user
    /// (or out of date) to <c>element_owned_by_other</c>, the same error the check before the change raises.
    /// </summary>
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
    /// <returns>
    /// The structured exception; the failure description is stored as <see cref="DataClass.FreeText"/> model text (it
    /// may embed element names) so egress filters them.
    /// </returns>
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

        if (primary.FailureName is not null)
        {
            details["failureName"] = new(primary.FailureName, false, DataClass.Technical);
        }

        if (primary.ElementIds.Count > 0)
        {
            string ids = string.Join(", ", primary.ElementIds.Select(static id => id.ToString(CultureInfo.InvariantCulture)));
            details["elementIds"] = new(ids, false, DataClass.Technical);
        }

        return new BimproxyException(
            ErrorCodes.RevitFailure,
            "Revit rolled back the change due to a blocking failure or a warning that was not accepted.",
            string.Equals(primary.Severity, "Warning", StringComparison.OrdinalIgnoreCase)
                ? "The call asked to roll back on a warning: keep it by dropping 'onWarning' or listing 'details.failureName' in 'acceptWarnings'."
                : "Inspect 'details.description' and 'details.elementIds', adjust the geometry, constraints or references, and retry.",
            details);
    }
}
