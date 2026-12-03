// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Thread-safe store of one-shot alias reveal grants.
/// An authorized alias is allowed in clear for the NEXT response of the same MCP session ONLY, then
/// immediately removed so subsequent responses mask it again. Disconnecting the MCP session clears any
/// unconsumed grants so another session never inherits them.
/// </summary>
public sealed class OneShotRevealStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> _bySession = new(StringComparer.Ordinal);

    /// <summary>Raised whenever a reveal grant is added, consumed, or cleared (never carries real values).</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Grants a one-shot clear-text reveal for <paramref name="alias"/> on <paramref name="projectKey"/>
    /// for the next response of <paramref name="sessionId"/>.
    /// </summary>
    /// <param name="sessionId">Active MCP session identifier.</param>
    /// <param name="projectKey">Project key owning the alias.</param>
    /// <param name="alias">BIMproxy alias token (e.g. <c>PROJECT_1</c>).</param>
    /// <returns>True when newly armed; false if the alias was already armed for this session and project.</returns>
    public bool Grant(string sessionId, string projectKey, string alias)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("Session id must not be empty.", nameof(sessionId));
        }

        if (string.IsNullOrWhiteSpace(projectKey))
        {
            throw new ArgumentException("Project key must not be empty.", nameof(projectKey));
        }

        if (!IsValidAlias(alias))
        {
            throw new ArgumentException("Alias must be a valid BIMproxy alias token (e.g. PROJECT_1).", nameof(alias));
        }

        bool added;
        lock (_gate)
        {
            if (!_bySession.TryGetValue(sessionId, out Dictionary<string, HashSet<string>>? projects))
            {
                projects = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                _bySession[sessionId] = projects;
            }

            if (!projects.TryGetValue(projectKey, out HashSet<string>? aliases))
            {
                aliases = new HashSet<string>(StringComparer.Ordinal);
                projects[projectKey] = aliases;
            }

            added = aliases.Add(alias);
        }

        if (added)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return added;
    }

    /// <summary>
    /// Atomically consumes all pending reveal grants for <paramref name="sessionId"/> on its next response,
    /// returning the aliases that belong to <paramref name="projectKey"/>. Any grant for another project in
    /// the same session is also consumed so reveals never linger past the next response.
    /// </summary>
    /// <param name="sessionId">MCP session identifier.</param>
    /// <param name="projectKey">Project key of the response being built (may be null).</param>
    /// <returns>The aliases allowed in clear for this response only, or an empty collection.</returns>
    public IReadOnlyCollection<string> ConsumeForNextResponse(string? sessionId, string? projectKey)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Array.Empty<string>();
        }

        Dictionary<string, HashSet<string>>? removed;
        lock (_gate)
        {
            if (!_bySession.TryGetValue(sessionId!, out removed))
            {
                return Array.Empty<string>();
            }

            _ = _bySession.Remove(sessionId!);
        }

        Changed?.Invoke(this, EventArgs.Empty);

        if (projectKey is null || !removed.TryGetValue(projectKey, out HashSet<string>? matching) || matching.Count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new string[matching.Count];
        matching.CopyTo(result);
        return result;
    }

    /// <summary>Clears all unconsumed grants when an MCP session disconnects.</summary>
    /// <param name="sessionId">Disconnected MCP session identifier.</param>
    public void ClearSession(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        bool removed;
        lock (_gate)
        {
            removed = _bySession.Remove(sessionId!);
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Returns whether <paramref name="alias"/> is currently armed for reveal on <paramref name="projectKey"/> in any session.</summary>
    /// <param name="projectKey">Project key.</param>
    /// <param name="alias">Alias token.</param>
    /// <returns>True when armed.</returns>
    public bool IsPending(string? projectKey, string? alias)
    {
        if (string.IsNullOrWhiteSpace(projectKey) || string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        lock (_gate)
        {
            foreach (Dictionary<string, HashSet<string>> projects in _bySession.Values)
            {
                if (projects.TryGetValue(projectKey!, out HashSet<string>? aliases) && aliases.Contains(alias!))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Returns whether <paramref name="alias"/> is armed for reveal for the specified session and project.</summary>
    /// <param name="sessionId">MCP session identifier.</param>
    /// <param name="projectKey">Project key.</param>
    /// <param name="alias">Alias token.</param>
    /// <returns>True when armed.</returns>
    public bool IsPendingForSession(string? sessionId, string? projectKey, string? alias)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(projectKey) || string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        lock (_gate)
        {
            return _bySession.TryGetValue(sessionId!, out Dictionary<string, HashSet<string>>? projects)
                && projects.TryGetValue(projectKey!, out HashSet<string>? aliases)
                && aliases.Contains(alias!);
        }
    }

    /// <summary>Validates that <paramref name="alias"/> is an exact BIMproxy alias token (e.g. <c>PROJECT_1</c>).</summary>
    /// <param name="alias">Candidate alias string.</param>
    /// <returns>True when valid.</returns>
    public static bool IsValidAlias(string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        Match match = Aliases.AliasPattern.Match(alias!);
        return match.Success && match.Index == 0 && match.Length == alias!.Length;
    }
}

/// <summary>Controller invoked by the BIMproxy window ("What the AI sees") to authorize a one-shot clear-text reveal.</summary>
public interface IRevealController
{
    /// <summary>Raised whenever pending reveal state changes.</summary>
    event EventHandler? Changed;

    /// <summary>Returns whether the specified alias is currently pending reveal for the next response.</summary>
    /// <param name="projectKey">Project key.</param>
    /// <param name="aliasToken">Alias token.</param>
    /// <returns>True when pending.</returns>
    bool IsPending(string? projectKey, string? aliasToken);

    /// <summary>
    /// Authorizes sending <paramref name="aliasToken"/> in clear for the next response of the active MCP session only,
    /// and records a <c>reveal</c> audit journal entry containing the alias (never the real value).
    /// </summary>
    /// <param name="projectKey">Project key.</param>
    /// <param name="aliasToken">Alias token.</param>
    /// <returns>True when authorized; false when no active MCP session is connected or the alias is unknown.</returns>
    bool AuthorizeReveal(string projectKey, string aliasToken);
}
