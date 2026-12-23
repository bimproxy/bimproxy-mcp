// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Core.Writes;

/// <summary>Sensitive element kinds whose deletion always requires confirmation (docs/adr/0020-write-pipeline.md §3).</summary>
[Flags]
public enum SensitiveDeletedKinds
{
    /// <summary>None of the sensitive element kinds.</summary>
    None = 0,

    /// <summary>One or more views.</summary>
    View = 1 << 0,

    /// <summary>One or more sheets.</summary>
    Sheet = 1 << 1,

    /// <summary>One or more levels.</summary>
    Level = 1 << 2,

    /// <summary>One or more families.</summary>
    Family = 1 << 3,
}

/// <summary>Outcome of evaluating <see cref="WritePolicy"/>.</summary>
public enum PolicyAction
{
    /// <summary>Proceed with execution.</summary>
    Run,

    /// <summary>Require user confirmation before writing.</summary>
    Confirm,

    /// <summary>Refuse execution unconditionally (<c>confirm: true</c> never overrides Refusal).</summary>
    Refuse,
}

/// <summary>Pure impact summary passed from a write handler's plan into <see cref="WritePolicy"/>.</summary>
/// <param name="CreateCount">Expected number of elements created.</param>
/// <param name="ModifyCount">Expected number of elements modified.</param>
/// <param name="DeleteCount">Expected number of elements deleted (including dependents).</param>
/// <param name="DeletedKinds">Sensitive element kinds among the deletions.</param>
/// <param name="Summary">One-line technical summary (never contains model text).</param>
/// <param name="AlwaysConfirm">True for operations that always require confirmation (level deletion, purge, save, close, sync).</param>
/// <param name="OffCharterTypeName">
/// Name of a type this write would create that the practice charter does not allow (ADR 0034); null otherwise.
/// </param>
/// <param name="OwnModifyCount">Part of <paramref name="ModifyCount"/> that elements created by this session make up (not counted).</param>
/// <param name="OwnDeleteCount">Part of <paramref name="DeleteCount"/> that elements created by this session make up (not counted).</param>
public sealed record WriteImpact(
    int CreateCount,
    int ModifyCount,
    int DeleteCount,
    SensitiveDeletedKinds DeletedKinds,
    string Summary,
    bool AlwaysConfirm = false,
    string? OffCharterTypeName = null,
    int OwnModifyCount = 0,
    int OwnDeleteCount = 0)
{
    /// <summary>Gets the modifications that count in the thresholds.</summary>
    public int CountedModify => Math.Max(0, ModifyCount - Math.Max(0, OwnModifyCount));

    /// <summary>Gets the deletions that count in the thresholds.</summary>
    public int CountedDelete => Math.Max(0, DeleteCount - Math.Max(0, OwnDeleteCount));

    /// <summary>
    /// Gets a value indicating whether this write only deletes elements that committed writes of this session created:
    /// every deleted element (requested and dependent) is own, nothing is created, no foreign element is modified, and
    /// no always-confirm reason (purge, save, close, file overwrite, ...) or charter reason applies. Such a deletion
    /// needs no confirmation and no approval card, whatever the kind of the elements and whatever their number.
    /// </summary>
    public bool IsAllOwnDeletion =>
        DeleteCount > 0
        && OwnDeleteCount >= DeleteCount
        && CreateCount == 0
        && CountedModify == 0
        && !AlwaysConfirm
        && OffCharterTypeName is null;
}

/// <summary>Result of evaluating <see cref="WritePolicy.Decide"/>.</summary>
/// <param name="Action">Run, Confirm or Refuse</param>
/// <param name="EffectiveRisk">Declared risk, upgraded to <see cref="RiskLevel.Destructive"/></param>
/// <param name="Reason">Technical explanation when confirmation or refusal is triggered</param>
/// <param name="Reversible">False when any element is deleted; true otherwise</param>
/// <param name="RequiresRevitApproval">True when optional "Approve in Revit" mode applies to <paramref name="EffectiveRisk"/></param>
/// <param name="OwnElementsOnly">
/// True when the write would have needed a confirmation or an approval, but it only deletes elements this session created
/// (<see cref="WriteImpact.IsAllOwnDeletion"/>): it runs without either.
/// </param>
public sealed record PolicyDecision(
    PolicyAction Action,
    RiskLevel EffectiveRisk,
    string? Reason,
    bool Reversible,
    bool RequiresRevitApproval = false,
    bool OwnElementsOnly = false);

/// <summary>Pure permission and safety-threshold evaluator for write operations.</summary>
public static class WritePolicy
{
    /// <summary>Evaluates whether a planned write may run directly, needs confirmation, or is refused.</summary>
    public static PolicyDecision Decide(
        RiskLevel declaredRisk,
        WriteImpact impact,
        WriteThresholds thresholds,
        bool confirm,
        bool scriptEnabled = false,
        ApprovalModeSettings? approvalMode = null,
        bool approvedInRevit = false,
        int? deletedByThisCall = null)
    {
        if (impact is null)
        {
            throw new ArgumentNullException(nameof(impact));
        }

        if (thresholds is null)
        {
            throw new ArgumentNullException(nameof(thresholds));
        }

        bool reversible = impact.DeleteCount == 0;

        if (declaredRisk == RiskLevel.Script && !scriptEnabled)
        {
            return new PolicyDecision(
                PolicyAction.Refuse,
                RiskLevel.Script,
                "Script execution is disabled in BIMproxy settings.",
                reversible);
        }

        bool modifyExceedsThreshold = impact.CountedModify > thresholds.MaxModifyWithoutConfirm;
        RiskLevel effectiveRisk = modifyExceedsThreshold && declaredRisk < RiskLevel.Destructive
            ? RiskLevel.Destructive
            : declaredRisk;

        string? confirmReason = GetConfirmationReason(impact, thresholds, modifyExceedsThreshold);

        // A change that needs a human (a threshold, an always-confirm operation, a sensitive deletion) goes to the Revit card
        // when destructive changes are approved there, whatever its declared risk: the AI cannot confirm it by itself.
        // With the scope All, so does any deletion of an element the session did not create, even inside an ordinary write.
        bool deletesExisting = (deletedByThisCall ?? impact.CountedDelete) > 0 && approvalMode?.DestructiveScope == ApprovalDestructiveScope.All;
        bool approvalNeeded = approvalMode?.RequiresApproval(effectiveRisk, needsHuman: confirmReason is not null || deletesExisting) == true;

        // Own work is free to delete: when every removed element was created by this session, neither the confirmation nor
        // the Revit card applies, whatever the kind, the count or the approval scope. Reported so the response can say why.
        if (impact.IsAllOwnDeletion)
        {
            return new PolicyDecision(PolicyAction.Run, effectiveRisk, null, reversible, OwnElementsOnly: confirmReason is not null || approvalNeeded);
        }

        if (approvalNeeded)
        {
            string approvalReason = confirmReason
                ?? (deletesExisting
                    ? "Deleting elements this session did not create needs the user's approval in Revit."
                    : FormatApprovalModeReason(effectiveRisk));
            return approvedInRevit
                ? new PolicyDecision(PolicyAction.Run, effectiveRisk, approvalReason, reversible, RequiresRevitApproval: true)
                : new PolicyDecision(PolicyAction.Confirm, effectiveRisk, approvalReason, reversible, RequiresRevitApproval: true);
        }

        if (confirmReason is null)
        {
            return new PolicyDecision(PolicyAction.Run, effectiveRisk, null, reversible);
        }

        return confirm
            ? new PolicyDecision(PolicyAction.Run, effectiveRisk, confirmReason, reversible)
            : new PolicyDecision(PolicyAction.Confirm, effectiveRisk, confirmReason, reversible);
    }

    private static string FormatApprovalModeReason(RiskLevel effectiveRisk) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "Approve in Revit mode is enabled for {0} operations.",
            effectiveRisk);

    private static string? GetConfirmationReason(WriteImpact impact, WriteThresholds thresholds, bool modifyExceedsThreshold)
    {
        if ((impact.DeletedKinds & SensitiveDeletedKinds.Level) != 0)
        {
            return "Deleting a level always requires user confirmation.";
        }

        if (impact.AlwaysConfirm)
        {
            return "This operation always requires user confirmation.";
        }

        if (impact.OffCharterTypeName is not null)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "The type name '{0}' is not listed in the practice charter (get_project_rules). Confirm to create it anyway.",
                impact.OffCharterTypeName);
        }

        if (impact.DeletedKinds != SensitiveDeletedKinds.None)
        {
            return "Deleting views, sheets, levels or families requires user confirmation.";
        }

        if (impact.CountedDelete > thresholds.MaxDeleteWithoutConfirm)
        {
            return impact.OwnDeleteCount > 0
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "Deleting {0} element(s) ({1} created by this session, not counted) exceeds the confirmation threshold of {2}.",
                    impact.DeleteCount,
                    impact.OwnDeleteCount,
                    thresholds.MaxDeleteWithoutConfirm)
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "Deleting {0} element(s) exceeds the confirmation threshold of {1}.",
                    impact.DeleteCount,
                    thresholds.MaxDeleteWithoutConfirm);
        }

        if (modifyExceedsThreshold)
        {
            return impact.OwnModifyCount > 0
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "Modifying {0} element(s) ({1} created by this session, not counted) exceeds the threshold of {2} and upgrades the call to Destructive.",
                    impact.ModifyCount,
                    impact.OwnModifyCount,
                    thresholds.MaxModifyWithoutConfirm)
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "Modifying {0} element(s) exceeds the threshold of {1} and upgrades the call to Destructive.",
                    impact.ModifyCount,
                    thresholds.MaxModifyWithoutConfirm);
        }

        return null;
    }
}
