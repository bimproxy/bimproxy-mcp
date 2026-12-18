// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Coordination;

/// <summary>A checked <c>central_model</c> request.</summary>
public sealed record CentralModelPlan(string Operation, string? Comment, bool RelinquishAll)
{
    /// <summary>Gets whether the operation needs the "Synchronize with central" setting.</summary>
    public bool NeedsSetting => Operation != CentralOperations.ReloadLatest;

    /// <summary>Gets whether the operation needs the user's approval in the BIMproxy window.</summary>
    public bool NeedsHumanApproval => Operation == CentralOperations.Synchronize;
}

/// <summary>What the handler knows about the document before a central model action.</summary>
public sealed record CentralModelFacts(bool IsWorkshared, bool IsDetached, bool IsReadOnly, bool IsLinked, bool IsFamily);

/// <summary>Pure rules of <c>central_model</c> (ADR 0038): arguments, setting, document state.</summary>
public static class CentralModelRules
{
    /// <summary>Checks the arguments of a request.</summary>
    public static CentralModelPlan Check(CentralModelRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        string operation = (request.Operation ?? string.Empty).Trim().ToLowerInvariant();
        if (operation is not (CentralOperations.ReloadLatest or CentralOperations.Relinquish or CentralOperations.Synchronize))
        {
            throw Invalid("Unknown operation.", "Use 'reload_latest', 'relinquish' or 'synchronize'.");
        }

        string? comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment!.Trim();
        if (operation != CentralOperations.Synchronize)
        {
            if (comment is not null || request.RelinquishAll is not null)
            {
                throw Invalid("'comment' and 'relinquishAll' only apply to 'synchronize'.", "Remove them.");
            }

            return new CentralModelPlan(operation, null, false);
        }

        if (comment is null)
        {
            throw Invalid("A synchronization needs a 'comment'.", "Write one line for the central model history, for example what the user changed.");
        }

        if (comment.Length > CentralModelTool.MaxCommentLength || comment.Any(char.IsControl))
        {
            throw Invalid(
                "The 'comment' is too long or holds control characters.",
                "Use one line of at most " + CentralModelTool.MaxCommentLength + " characters.");
        }

        return new CentralModelPlan(operation, comment, request.RelinquishAll == true);
    }

    /// <summary>Refuses an operation that needs the user's setting when it is off.</summary>
    public static void EnsureAllowed(CentralModelPlan plan, bool centralActionsEnabled)
    {
        if (plan is null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        if (plan.NeedsSetting && !centralActionsEnabled)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + plan.Operation + "' is off: the user has not turned on 'Synchronize with central' in the BIMproxy settings.",
                "Ask the user to turn it on in the BIMproxy settings if they want it, or to do it in Revit. Do not try another way.");
        }
    }

    /// <summary>Refuses enabling worksharing while the user's setting is off.</summary>
    public static void EnsureEnableWorksharingAllowed(bool centralActionsEnabled)
    {
        if (!centralActionsEnabled)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'enable_worksharing' is off: the user has not turned on 'Synchronize with central' in the BIMproxy settings.",
                "Ask the user to turn it on in the BIMproxy settings if they want it, or to enable worksharing in Revit. Do not try another way.");
        }
    }

    /// <summary>Refuses a document a central model action makes no sense for.</summary>
    public static void EnsureDocument(CentralModelFacts facts)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        if (facts.IsLinked || facts.IsFamily)
        {
            throw Invalid("Only a project document can have a central model.", "Target a workshared project document.");
        }

        if (!facts.IsWorkshared)
        {
            throw Invalid("The model is not workshared: it has no central model.", "Nothing to do.");
        }

        if (facts.IsDetached)
        {
            throw Invalid("The model is detached from its central model.", "A detached model cannot reload, relinquish or synchronize; ask the user.");
        }

        if (facts.IsReadOnly)
        {
            throw new BimproxyException(ErrorCodes.DocumentReadOnly, "The document is read-only.", "Ask the user why it is read-only.");
        }
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
