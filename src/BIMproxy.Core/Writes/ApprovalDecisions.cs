// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Responses;

namespace BIMproxy.Core.Writes;

/// <summary>
/// The approval decision labels a call records in the audit journal, and what each tells the AI in the <c>authorization</c>
/// field of the write response. One source: what is journaled is what is reported.
/// </summary>
public static class ApprovalDecisions
{
    /// <summary>Label of a write that only deleted elements the session created.</summary>
    public const string OwnElements = "own-elements";

    /// <summary>Label of a write the user approved on the card in Revit.</summary>
    public const string ApprovedInRevit = "approved-revit";

    /// <summary>Label of a write the call confirmed with <c>confirm: true</c> after a <c>confirmation_required</c>.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>Label of a script the user approved with Run.</summary>
    public const string ApprovedScript = "approved-script";

    /// <summary>Label of a script the user trusted until Revit closes.</summary>
    public const string TrustedScript = "trusted-script";

    /// <summary>Maps the approval decision of a call (null when nothing needed approval) to the value of <c>authorization</c>.</summary>
    public static string ToAuthorization(string? decision) => decision switch
    {
        ApprovedInRevit or ApprovedScript or TrustedScript => WriteAuthorization.ApprovedInRevit,
        Confirmed => WriteAuthorization.ConfirmedInChat,
        OwnElements => WriteAuthorization.OwnElements,
        _ => WriteAuthorization.Direct,
    };

    /// <summary>
    /// Gets the approval decision label of a write that the policy let run: the Revit card when it was approved, the
    /// elements of the session when no confirmation was needed for that reason alone, the confirmation of the call when
    /// there was a reason to confirm, null when nothing needed approval.
    /// </summary>
    public static string? Of(PolicyDecision decision, bool approvedInRevit, bool confirm)
    {
        if (decision is null)
        {
            throw new System.ArgumentNullException(nameof(decision));
        }

        if (approvedInRevit)
        {
            return ApprovedInRevit;
        }

        if (decision.OwnElementsOnly)
        {
            return OwnElements;
        }

        return decision.Reason is not null && confirm ? Confirmed : null;
    }
}
