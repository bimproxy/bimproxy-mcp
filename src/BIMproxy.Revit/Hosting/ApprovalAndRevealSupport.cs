// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Hosting;

/// <summary>
/// Tracks live authenticated IPC connections and identifies the active MCP server session so one-shot
/// alias reveals apply strictly to the next response of that same MCP session and clear on disconnect.
/// </summary>
public sealed class McpSessionTracker
{
    private const string McpServerClientName = "BIMproxy.Server";

    private readonly object _gate = new();
    private readonly OneShotRevealStore _reveals;
    private readonly Dictionary<string, string> _liveConnections = new(StringComparer.Ordinal);
    private readonly List<string> _connectionOrder = [];
    private string? _lastToolCallSessionId;
    private string? _lastClientName;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="reveals">One-shot reveal store cleared when a session disconnects.</param>
    public McpSessionTracker(OneShotRevealStore reveals)
    {
        _reveals = reveals ?? throw new ArgumentNullException(nameof(reveals));
    }

    /// <summary>Records a newly authenticated IPC connection.</summary>
    /// <param name="connectionId">Unique connection identifier.</param>
    /// <param name="clientName">Hello client name (e.g. <c>BIMproxy.Server</c>).</param>
    public void OnConnectionOpened(string connectionId, string clientName)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        lock (_gate)
        {
            _liveConnections[connectionId] = clientName ?? string.Empty;
            _ = _connectionOrder.Remove(connectionId);
            _connectionOrder.Add(connectionId);
        }
    }

    /// <summary>Records a closed IPC connection and immediately clears any unconsumed reveals for it.</summary>
    /// <param name="connectionId">Closed connection identifier.</param>
    public void OnConnectionClosed(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        lock (_gate)
        {
            _ = _liveConnections.Remove(connectionId);
            _ = _connectionOrder.Remove(connectionId);
            if (string.Equals(_lastToolCallSessionId, connectionId, StringComparison.Ordinal))
            {
                _lastToolCallSessionId = null;
            }
        }

        _reveals.ClearSession(connectionId);
    }

    /// <summary>Records that an MCP tool call arrived on <paramref name="connectionId"/>.</summary>
    /// <param name="connectionId">Connection identifier.</param>
    /// <param name="clientName">Optional MCP client display name.</param>
    public void RecordToolCallSession(string? connectionId, string? clientName)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        lock (_gate)
        {
            _lastToolCallSessionId = connectionId;
            if (!string.IsNullOrWhiteSpace(clientName))
            {
                _lastClientName = clientName;
            }
        }
    }

    /// <summary>Returns the currently active MCP session identifier and client name, or null when no MCP server is connected.</summary>
    /// <param name="clientName">Last known MCP client display name.</param>
    /// <returns>The active session id, or null.</returns>
    public string? GetActiveMcpSessionId(out string? clientName)
    {
        lock (_gate)
        {
            clientName = _lastClientName;
            if (_lastToolCallSessionId is not null && _liveConnections.ContainsKey(_lastToolCallSessionId))
            {
                return _lastToolCallSessionId;
            }

            for (int i = _connectionOrder.Count - 1; i >= 0; i--)
            {
                string id = _connectionOrder[i];
                if (_liveConnections.TryGetValue(id, out string? name)
                    && string.Equals(name, McpServerClientName, StringComparison.Ordinal))
                {
                    return id;
                }
            }

            return null;
        }
    }
}

/// <summary>
/// Connects the BIMproxy window's Approve / Refuse actions and timeout expirations to the shared IPC channel
/// (<see cref="AddinHost.SendRequestToAllAsync"/>) and the hash-chained audit journal.
/// </summary>
internal sealed class AddinApprovalResponder : IApprovalResponder, IDisposable
{
    private readonly AddinHost _host;
    private readonly ApprovalStateMachine _stateMachine;
    private readonly IAuditJournal _journal;
    private readonly IActivityFeed _activity;
    private readonly HostIdentity _identity;
    private readonly BimproxySettingsStore _settings;
    private readonly ActiveProjectTracker _activeProject;
    private readonly AwaitingApprovalCalls _awaiting;

    public AddinApprovalResponder(
        AddinHost host,
        ApprovalStateMachine stateMachine,
        IAuditJournal journal,
        IActivityFeed activity,
        HostIdentity identity,
        BimproxySettingsStore settings,
        ActiveProjectTracker activeProject,
        AwaitingApprovalCalls awaiting)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _activeProject = activeProject ?? throw new ArgumentNullException(nameof(activeProject));
        _awaiting = awaiting ?? throw new ArgumentNullException(nameof(awaiting));

        _stateMachine.Resolved += OnApprovalResolved;
    }

    public async Task<bool> DecideAsync(string approvalId, bool approved, CancellationToken cancellationToken)
    {
        ApprovalResolution? resolution = _stateMachine.Decide(approvalId, approved);
        if (resolution is null)
        {
            return false;
        }

        JsonElement payload = JsonSerializer.SerializeToElement(
            new ApprovalDecisionMessage(approvalId, approved),
            ApprovalJsonContext.Default.ApprovalDecisionMessage);
        _ = await _host.SendRequestToAllAsync(ApprovalProtocol.DecideMethod, payload, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public void Dispose() => _stateMachine.Resolved -= OnApprovalResolved;

    private void OnApprovalResolved(object? sender, ApprovalResolution resolution)
    {
        // Approved calls continue to ToolDispatcher, which writes the final AuditEntry with Approval = "approved-revit".
        if (resolution.Approved)
        {
            return;
        }

        string approvalLabel = resolution.Status switch
        {
            ApprovalStatus.Refused => "refused-revit",
            ApprovalStatus.TimedOut => "timeout-revit",
            _ => "cancelled-revit",
        };
        string errorCode = resolution.Status == ApprovalStatus.Cancelled
            ? ErrorCodes.Cancelled
            : ErrorCodes.ConfirmationDeclined;

        // The dispatcher remembered the real call when it asked for the approval: journal that, not an empty call.
        AwaitingApprovalCall? call = _awaiting.Take(resolution.CallId);
        _journal.Append(new AuditEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            SessionId = _identity.InstanceId,
            CallId = resolution.CallId,
            ClientName = call?.ClientName,
            Tool = resolution.Tool,
            ToolVersion = 1,
            Risk = FormatRiskTitle(resolution.EffectiveRisk),
            Approval = approvalLabel,
            DocumentId = call?.DocumentId,
            DocumentTitle = null,
            ArgumentsJson = call?.ArgumentsJson ?? "{}",
            ResponseJson = AuditJson.ApprovalOutcome(errorCode, approvalLabel),
            IsError = true,
            ErrorCode = errorCode,
            AffectedElements = Array.Empty<ElementRef>(),
            DurationMs = 0,
            PrivacyLevel = _settings.Current.PrivacyLevel.ToString().ToLowerInvariant(),
            ProjectKey = call?.ProjectKey ?? _activeProject.Current,
        });

        _activity.Publish(new ActivityEvent(
            resolution.CallId,
            resolution.Tool,
            ActivityState.Cancelled,
            DateTimeOffset.UtcNow,
            TimeSpan.Zero,
            errorCode));
    }

    private static string FormatRiskTitle(string risk) => risk.ToLowerInvariant() switch
    {
        "destructive" => "Destructive",
        "script" => "Script",
        _ => "Write",
    };
}

/// <summary>
/// Authorizes one-shot clear-text reveals from "What the AI sees" for the active MCP session only
/// and appends a hash-chained <c>reveal</c> audit journal entry carrying only the alias (never the real value).
/// </summary>
internal sealed class AddinRevealController : IRevealController
{
    private readonly OneShotRevealStore _store;
    private readonly IAliasTableProvider _aliasTables;
    private readonly McpSessionTracker _sessions;
    private readonly IAuditJournal _journal;
    private readonly HostIdentity _identity;
    private readonly BimproxySettingsStore _settings;

    public AddinRevealController(
        OneShotRevealStore store,
        IAliasTableProvider aliasTables,
        McpSessionTracker sessions,
        IAuditJournal journal,
        HostIdentity identity,
        BimproxySettingsStore settings)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _aliasTables = aliasTables ?? throw new ArgumentNullException(nameof(aliasTables));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public event EventHandler? Changed
    {
        add => _store.Changed += value;
        remove => _store.Changed -= value;
    }

    public bool IsPending(string? projectKey, string? aliasToken) =>
        _store.IsPending(projectKey, aliasToken);

    public bool AuthorizeReveal(string projectKey, string aliasToken)
    {
        if (string.IsNullOrWhiteSpace(projectKey) || !OneShotRevealStore.IsValidAlias(aliasToken))
        {
            return false;
        }

        AliasTable table = _aliasTables.GetTable(projectKey);
        if (!table.TryResolve(aliasToken, out _))
        {
            return false;
        }

        string? sessionId = _sessions.GetActiveMcpSessionId(out string? clientName);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        _ = _store.Grant(sessionId!, projectKey, aliasToken);

        // Journal entry carries ONLY the alias token, never the real sensitive value.
        _journal.Append(new AuditEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            SessionId = _identity.InstanceId,
            CallId = Guid.NewGuid().ToString("N"),
            ClientName = clientName,
            Tool = "reveal",
            ToolVersion = 1,
            Risk = "Privacy",
            Approval = "reveal",
            DocumentId = null,
            DocumentTitle = null,
            ArgumentsJson = AuditJson.RevealArguments(aliasToken),
            ResponseJson = AuditJson.RevealResponse(aliasToken),
            IsError = false,
            ErrorCode = null,
            AffectedElements = Array.Empty<ElementRef>(),
            DurationMs = 0,
            PrivacyLevel = _settings.Current.PrivacyLevel.ToString().ToLowerInvariant(),
            ProjectKey = projectKey,
        });

        return true;
    }
}
