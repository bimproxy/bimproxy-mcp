// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Contracts.Tools.Worksets;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Coordination;

/// <summary>Checked arguments of <c>manage_worksets</c>.</summary>
/// <param name="Operation">create or rename</param>
/// <param name="WorksetId">Workset to rename, or null for create</param>
/// <param name="Name">Trimmed new name</param>
public sealed record ManageWorksetsPlan(string Operation, int? WorksetId, string Name);

/// <summary>Pure argument rules of the workset tools.</summary>
public static class WorksetRules
{
    /// <summary>Maximum number of worksets in one <c>worksetVisibility</c> list.</summary>
    public const int MaxVisibilityChanges = 50;


    /// <summary>The message of every refusal of a team action.</summary>
    public const string TeamActionRefusal =
        "Reload latest, relinquish and synchronize are done with central_model; this tool never changes who owns a workset or an element, and central_model can give them back.";

    // Characters Revit refuses in a workset name.
    private static readonly char[] ProhibitedNameCharacters = ['{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~'];

    // Words of team actions, refused with their own message rather than as an unknown operation.
    private static readonly string[] TeamActionWords = ["sync", "relinquish", "reload", "borrow", "checkout", "check_out", "owner", "release", "central", "editable"];

    /// <summary>Checks the arguments of <c>manage_worksets</c>.</summary>
    public static ManageWorksetsPlan CheckManageWorksets(ManageWorksetsRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        string operation = request.Operation?.Trim() ?? string.Empty;
        switch (operation)
        {
            case WorksetOperations.Create:
                if (request.WorksetId is not null)
                {
                    throw Invalid("'create' takes no 'worksetId'.", "Leave 'worksetId' out to create a workset.");
                }

                return new ManageWorksetsPlan(operation, null, CheckName(request.Name));

            case WorksetOperations.Rename:
                if (request.WorksetId is not { } id || id < 0)
                {
                    throw Invalid("'rename' needs 'worksetId', the id of a user workset.", "Call list_worksets and use the 'id' of the workset.");
                }

                return new ManageWorksetsPlan(operation, id, CheckName(request.Name));

            default:
                if (IsTeamAction(operation))
                {
                    throw Invalid(TeamActionRefusal, "Call central_model (relinquish and synchronize need the user's 'Synchronize with central' setting), or ask the user to do it in Revit.");
                }

                throw Invalid("Unknown operation '" + operation + "'.", "Use 'create' or 'rename'.");
        }
    }

    /// <summary>Checks a workset name and returns it trimmed.</summary>
    public static string CheckName(string? name)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw Invalid("'name' is required.", "Pass the name of the workset.");
        }

        int bad = trimmed.IndexOfAny(ProhibitedNameCharacters);
        if (bad >= 0)
        {
            throw Invalid(
                "A workset name cannot contain '" + trimmed[bad].ToString(CultureInfo.InvariantCulture) + "'.",
                "Revit refuses { } [ ] | ; < > ? ` ~ in workset names.");
        }

        return trimmed;
    }

    /// <summary>
    /// Checks the <c>worksetVisibility</c> list of <c>set_view_properties</c>: the last entry of a workset wins, in the order of
    /// first appearance.
    /// </summary>
    public static IReadOnlyList<WorksetVisibilityChange> CheckVisibility(IReadOnlyList<WorksetVisibilityChange>? changes)
    {
        if (changes is null || changes.Count == 0)
        {
            return [];
        }

        if (changes.Count > MaxVisibilityChanges)
        {
            throw Invalid("'worksetVisibility' has more than 50 worksets.", "Pass at most 50 worksets.");
        }

        var result = new List<WorksetVisibilityChange>(changes.Count);
        foreach (WorksetVisibilityChange change in changes)
        {
            if (change is null || change.WorksetId < 0)
            {
                throw Invalid("'worksetVisibility' needs the id of a workset in each entry.", "Call list_worksets and use the 'id' of the workset.");
            }

            if (change.Visibility is not (WorksetVisibilities.Visible or WorksetVisibilities.Hidden or WorksetVisibilities.Global))
            {
                throw Invalid("Unknown workset visibility '" + change.Visibility + "'.", "Use visible, hidden or global.");
            }

            int existing = result.FindIndex(r => r.WorksetId == change.WorksetId);
            if (existing >= 0)
            {
                result[existing] = change;
            }
            else
            {
                result.Add(change);
            }
        }

        return result;
    }

    /// <summary>Builds the refusal of a change to a workset another user owns; the owner is <see cref="DataClass.Person"/> model text.</summary>
    public static BimproxyException OwnedByOther(string? owner)
    {
        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal)
        {
            ["reason"] = new("workset_owned_by_other", false, DataClass.Technical),
        };
        if (!string.IsNullOrWhiteSpace(owner))
        {
            details["owner"] = new(owner!, false, DataClass.Person);
        }

        return new BimproxyException(
            ErrorCodes.ElementOwnedByOther,
            "The workset is owned by another user in this workshared model; nothing was changed.",
            ElementOwnership.Hint,
            details);
    }

    private static bool IsTeamAction(string operation)
    {
        string lower = operation.ToLowerInvariant();
        return TeamActionWords.Any(word => lower.Contains(word));
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
