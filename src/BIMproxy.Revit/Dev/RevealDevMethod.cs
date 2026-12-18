// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System.Collections.Generic;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Privacy;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Authorizes the reveal of an alias and reports the recent audit journal (<c>reveal</c>).</summary>
internal sealed class RevealDevMethod
{
    private readonly IRevealController _revealController;
    private readonly IAuditJournal _journal;
    private readonly ActiveProjectTracker _activeProject;

    public RevealDevMethod(IRevealController revealController, IAuditJournal journal, ActiveProjectTracker activeProject)
    {
        _revealController = revealController;
        _journal = journal;
        _activeProject = activeProject;
    }

    public DevRevealResult HandleReveal(DevRevealParams request)
    {
        string action = string.IsNullOrWhiteSpace(request.Action) ? "status" : request.Action!;
        string? projectKey = string.IsNullOrWhiteSpace(request.ProjectKey) ? _activeProject.Current : request.ProjectKey;
        bool authorized = false;

        switch (action)
        {
            case "status":
                break;

            case "authorize":
                if (string.IsNullOrWhiteSpace(request.Alias) || string.IsNullOrWhiteSpace(projectKey))
                {
                    throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'authorize' requires 'alias' and an active project.");
                }

                authorized = _revealController.AuthorizeReveal(projectKey!, request.Alias!);
                break;

            case "recentJournal":
                break;

            default:
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Unknown action; expected 'status', 'authorize' or 'recentJournal'.");
        }

        bool isPending = _revealController.IsPending(projectKey, request.Alias);
        IReadOnlyList<AuditRecord> recent = _journal.GetRecent(200);
        var entries = new List<DevJournalEntrySummary>(recent.Count);
        for (int i = 0; i < recent.Count; i++)
        {
            AuditEntry e = recent[i].Entry;
            entries.Add(new DevJournalEntrySummary(e.Tool, e.Approval, e.ErrorCode, e.ArgumentsJson, e.CallId, e.AffectedElements.Count, e.ChainId, e.ChainStep, e.ChainDefinitionJson is not null));
        }

        return new DevRevealResult(authorized, isPending, projectKey, entries);
    }
}

internal sealed record DevRevealParams(
    string? Action = null,
    string? Alias = null,
    string? ProjectKey = null);

internal sealed record DevJournalEntrySummary(
    string Tool,
    string Approval,
    string? ErrorCode,
    string ArgumentsJson,
    string CallId = "",
    int AffectedElementCount = 0,
    string? ChainId = null,
    int? ChainStep = null,
    bool HasChainDefinition = false);

internal sealed record DevRevealResult(
    bool Authorized,
    bool IsPending,
    string? ProjectKey,
    IReadOnlyList<DevJournalEntrySummary> RecentJournal);
#endif
