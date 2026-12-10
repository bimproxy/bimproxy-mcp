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
/// <param name="OffCharterTypeName">Name of a type this write would create that the practice charter does not allow (ADR 0034); null otherwise. Asks for confirmation.</param>
public sealed record WriteImpact(
    int CreateCount,
    int ModifyCount,
    int DeleteCount,
    SensitiveDeletedKinds DeletedKinds,
    string Summary,
    bool AlwaysConfirm = false,
    string? OffCharterTypeName = null);

/// <summary>Result of evaluating <see cref="WritePolicy.Decide"/>.</summary>
/// <param name="Action">Run, Confirm or Refuse.</param>
/// <param name="EffectiveRisk">Declared risk, upgraded to <see cref="RiskLevel.Destructive"/> when modifications exceed the threshold.</param>
/// <param name="Reason">Technical explanation when confirmation or refusal is triggered; null when running directly.</param>
/// <param name="Reversible">False when any element is deleted; true otherwise.</param>
/// <param name="RequiresRevitApproval">True when optional "Approve in Revit" mode applies to <paramref name="EffectiveRisk"/>.</param>
public sealed record PolicyDecision(
    PolicyAction Action,
    RiskLevel EffectiveRisk,
    string? Reason,
    bool Reversible,
    bool RequiresRevitApproval = false);

/// <summary>
/// Pure permission and safety-threshold evaluator for write operations (docs/adr/0007-permissions-thresholds.md,
/// docs/adr/0020-write-pipeline.md §3).
/// </summary>
public static class WritePolicy
{
    /// <summary>Evaluates whether a planned write may run directly, needs confirmation, or is refused.</summary>
    /// <param name="declaredRisk">Risk level declared by the tool descriptor.</param>
    /// <param name="impact">Counted impact from the handler's <c>Plan</c>.</param>
    /// <param name="thresholds">Active safety thresholds.</param>
    /// <param name="confirm">Whether the caller passed <c>confirm: true</c>.</param>
    /// <param name="scriptEnabled">Whether arbitrary script execution is enabled in settings (default false).</param>
    /// <param name="approvalMode">Optional "Approve in Revit" mode settings (null or disabled by default).</param>
    /// <param name="approvedInRevit">True when the user already approved this call in the BIMproxy window.</param>
    /// <returns>The policy decision.</returns>
    public static PolicyDecision Decide(
        RiskLevel declaredRisk,
        WriteImpact impact,
        WriteThresholds thresholds,
        bool confirm,
        bool scriptEnabled = false,
        ApprovalModeSettings? approvalMode = null,
        bool approvedInRevit = false)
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

        bool modifyExceedsThreshold = impact.ModifyCount > thresholds.MaxModifyWithoutConfirm;
        RiskLevel effectiveRisk = modifyExceedsThreshold && declaredRisk < RiskLevel.Destructive
            ? RiskLevel.Destructive
            : declaredRisk;

        string? confirmReason = GetConfirmationReason(impact, thresholds, modifyExceedsThreshold);

        if (approvalMode?.RequiresApproval(effectiveRisk) == true)
        {
            string approvalReason = confirmReason ?? FormatApprovalModeReason(effectiveRisk);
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

        if (impact.DeleteCount > thresholds.MaxDeleteWithoutConfirm)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Deleting {0} element(s) exceeds the confirmation threshold of {1}.",
                impact.DeleteCount,
                thresholds.MaxDeleteWithoutConfirm);
        }

        if (modifyExceedsThreshold)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Modifying {0} element(s) exceeds the threshold of {1} and upgrades the call to Destructive.",
                impact.ModifyCount,
                thresholds.MaxModifyWithoutConfirm);
        }

        return null;
    }
}
