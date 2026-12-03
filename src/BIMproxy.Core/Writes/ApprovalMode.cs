// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Core.Writes;

/// <summary>
/// Settings for optional "Approve in Revit" mode (docs/adr/0007-permissions-thresholds.md §5). Disabled by default.
/// </summary>
/// <param name="Enabled">Whether approval in the BIMproxy window is required for selected risk levels (default false).</param>
/// <param name="Write">Require approval for <see cref="RiskLevel.Write"/> operations when <paramref name="Enabled"/> is true.</param>
/// <param name="Destructive">Require approval for <see cref="RiskLevel.Destructive"/> operations when <paramref name="Enabled"/> is true.</param>
/// <param name="Script">Require approval for <see cref="RiskLevel.Script"/> operations when <paramref name="Enabled"/> is true.</param>
public sealed record ApprovalModeSettings(
    bool Enabled = false,
    bool Write = true,
    bool Destructive = true,
    bool Script = true)
{
    /// <summary>Default approval timeout before an unanswered request fails with <c>confirmation_declined</c> (2 minutes).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Default approval mode settings (off by default).</summary>
    public static ApprovalModeSettings Default { get; } = new();

    /// <summary>Returns whether a write operation with the specified effective risk requires approval in the BIMproxy window.</summary>
    /// <param name="effectiveRisk">Effective risk level after policy threshold evaluation.</param>
    /// <returns>True when approval in Revit is required.</returns>
    public bool RequiresApproval(RiskLevel effectiveRisk)
    {
        if (!Enabled)
        {
            return false;
        }

        return effectiveRisk switch
        {
            RiskLevel.Write => Write,
            RiskLevel.Destructive => Destructive,
            RiskLevel.Script => Script,
            _ => false,
        };
    }
}

/// <summary>Lifecycle status of a Revit-window approval request.</summary>
public enum ApprovalStatus
{
    /// <summary>Waiting for the user to approve or refuse in the BIMproxy window.</summary>
    Pending,

    /// <summary>Approved by the user in the BIMproxy window.</summary>
    Approved,

    /// <summary>Refused by the user in the BIMproxy window.</summary>
    Refused,

    /// <summary>Timed out after 2 minutes without a user response.</summary>
    TimedOut,

    /// <summary>Cancelled by the MCP client or connection shutdown before the user answered.</summary>
    Cancelled,
}

/// <summary>A pending write operation awaiting approval in the BIMproxy window (technical data only; never model text).</summary>
/// <param name="ApprovalId">Unique identifier of this approval prompt.</param>
/// <param name="CallId">Correlation id of the originating tool call.</param>
/// <param name="Tool">MCP tool name (e.g. <c>create_wall</c>, <c>execute_batch</c>).</param>
/// <param name="Summary">One-line technical summary of what will change.</param>
/// <param name="CreateCount">Expected number of elements created.</param>
/// <param name="ModifyCount">Expected number of elements modified.</param>
/// <param name="DeleteCount">Expected number of elements deleted.</param>
/// <param name="Reversible">True when automatic undo is available; false when deletions require Ctrl+Z.</param>
/// <param name="EffectiveRisk">Effective risk wire name (<c>write</c>, <c>destructive</c>, <c>script</c>).</param>
/// <param name="Reason">Optional technical policy reason.</param>
/// <param name="RequestedAtUtc">UTC timestamp when the approval was requested.</param>
/// <param name="ExpiresAtUtc">UTC timestamp when the approval automatically expires.</param>
public sealed record PendingApproval(
    string ApprovalId,
    string CallId,
    string Tool,
    string Summary,
    int CreateCount,
    int ModifyCount,
    int DeleteCount,
    bool Reversible,
    string EffectiveRisk,
    string? Reason,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    /// <summary>Gets the IPC connection the request came from; its approvals are cancelled when it closes.</summary>
    public string? OriginConnectionId { get; init; }

    /// <summary>Gets the raw MCP client name of the call that asked (shown through <c>ClientDisplayName</c>), or null when unknown.</summary>
    public string? ClientName { get; init; }

    /// <summary>Gets the full C# code of a script waiting for approval (expert mode, ADR 0027), or null for any other request.</summary>
    public string? Code { get; init; }

    /// <summary>Gets the purpose the AI gave to a script waiting for approval, or null.</summary>
    public string? Purpose { get; init; }

    /// <summary>Gets the SHA-256 of the sealed code of a script waiting for approval: the grant is bound to it.</summary>
    public string? CodeHash { get; init; }

    /// <summary>Converts an IPC request message into a <see cref="PendingApproval"/>.</summary>
    /// <param name="message">The IPC payload.</param>
    /// <returns>The pending approval record.</returns>
    public static PendingApproval FromMessage(ApprovalRequestMessage message)
    {
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        return new PendingApproval(
            message.ApprovalId,
            message.CallId,
            message.Tool,
            message.Summary,
            message.CreateCount,
            message.ModifyCount,
            message.DeleteCount,
            message.Reversible,
            message.EffectiveRisk,
            message.Reason,
            message.RequestedAtUtc,
            message.ExpiresAtUtc)
        {
            ClientName = message.ClientName,
            Code = message.Code,
            Purpose = message.Purpose,
            CodeHash = message.CodeHash,
        };
    }
}

/// <summary>Final outcome recorded when a <see cref="PendingApproval"/> leaves the <see cref="ApprovalStatus.Pending"/> state.</summary>
/// <param name="ApprovalId">Approval prompt identifier.</param>
/// <param name="CallId">Originating tool call identifier.</param>
/// <param name="Tool">MCP tool name.</param>
/// <param name="EffectiveRisk">Effective risk wire name.</param>
/// <param name="Status">Terminal status.</param>
/// <param name="Approved">True only when <paramref name="Status"/> is <see cref="ApprovalStatus.Approved"/>.</param>
public sealed record ApprovalResolution(
    string ApprovalId,
    string CallId,
    string Tool,
    string EffectiveRisk,
    ApprovalStatus Status,
    bool Approved);

/// <summary>
/// Pure, thread-safe, clock-injected state machine for "Approve in Revit" requests.
/// Tracks pending approvals shown in the BIMproxy window, enforces expiration timeouts, and issues
/// single-use execution grants consumed by <c>RevitWriteHandler</c> on the approved replay so an AI client
/// cannot bypass window approval by sending <c>confirm: true</c>.
/// </summary>
public sealed class ApprovalStateMachine
{
    /// <summary>Maximum lifetime of an unconsumed single-use approval grant.</summary>
    public static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly List<PendingApproval> _pending = [];
    private readonly Dictionary<string, GrantedApproval> _grants = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance.</summary>
    /// <param name="utcNow">Optional UTC clock for deterministic unit tests; defaults to <see cref="DateTimeOffset.UtcNow"/>.</param>
    public ApprovalStateMachine(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Raised whenever the queue of pending approvals changes.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Raised once for each approval that transitions to a terminal state (Approved, Refused, TimedOut, Cancelled).</summary>
    public event EventHandler<ApprovalResolution>? Resolved;

    /// <summary>Gets the oldest non-expired pending approval to display in the window, or null when none is pending.</summary>
    public PendingApproval? ActiveApproval
    {
        get
        {
            List<ApprovalResolution>? expired;
            PendingApproval? active;
            lock (_gate)
            {
                expired = ExpireDueUnlocked(_utcNow());
                active = _pending.Count > 0 ? _pending[0] : null;
            }

            NotifyExpired(expired);
            return active;
        }
    }

    /// <summary>Gets the number of non-expired pending approvals.</summary>
    public int PendingCount
    {
        get
        {
            List<ApprovalResolution>? expired;
            int count;
            lock (_gate)
            {
                expired = ExpireDueUnlocked(_utcNow());
                count = _pending.Count;
            }

            NotifyExpired(expired);
            return count;
        }
    }

    /// <summary>Gets the remaining time before the current <see cref="ActiveApproval"/> expires, or <see cref="TimeSpan.Zero"/>.</summary>
    public TimeSpan RemainingTime
    {
        get
        {
            PendingApproval? active = ActiveApproval;
            if (active is null)
            {
                return TimeSpan.Zero;
            }

            TimeSpan remaining = active.ExpiresAtUtc - _utcNow();
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>Submits a new approval request to the window queue.</summary>
    /// <param name="request">Pending approval details.</param>
    public void Submit(PendingApproval request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.ApprovalId))
        {
            throw new ArgumentException("ApprovalId must not be empty.", nameof(request));
        }

        List<ApprovalResolution>? expired;
        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            expired = ExpireDueUnlocked(now);
            PruneGrantsUnlocked(now);
            int existing = FindIndexUnlocked(request.ApprovalId);
            if (existing >= 0)
            {
                _pending[existing] = request;
            }
            else
            {
                _pending.Add(request);
            }
        }

        NotifyExpired(expired);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Resolves a pending approval with the user's decision (Approve or Refuse).
    /// When approved, records a single-use grant for <c>(CallId, Tool)</c>.
    /// </summary>
    /// <param name="approvalId">Identifier of the pending approval.</param>
    /// <param name="approved">True to approve, false to refuse.</param>
    /// <returns>The terminal resolution when the approval was still pending and not expired; otherwise null.</returns>
    public ApprovalResolution? Decide(string approvalId, bool approved)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            return null;
        }

        List<ApprovalResolution>? expired;
        ApprovalResolution? resolution = null;
        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            expired = ExpireDueUnlocked(now);
            PruneGrantsUnlocked(now);
            int index = FindIndexUnlocked(approvalId);
            if (index >= 0)
            {
                PendingApproval item = _pending[index];
                _pending.RemoveAt(index);
                ApprovalStatus status = approved ? ApprovalStatus.Approved : ApprovalStatus.Refused;
                resolution = new ApprovalResolution(
                    item.ApprovalId,
                    item.CallId,
                    item.Tool,
                    item.EffectiveRisk,
                    status,
                    approved);
                if (approved)
                {
                    _grants[item.CallId] = new GrantedApproval(item.Tool, now + GrantLifetime, item.CodeHash);
                }
            }
        }

        NotifyExpired(expired);
        if (resolution is not null)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
            Resolved?.Invoke(this, resolution);
        }

        return resolution;
    }

    /// <summary>Cancels or expires a pending approval (for example on server-side timeout or MCP client cancellation).</summary>
    /// <param name="approvalId">Identifier of the pending approval.</param>
    /// <param name="timedOut">True when the 2-minute approval timeout elapsed; false for cancellation.</param>
    /// <returns>The terminal resolution when the approval was still pending; otherwise null.</returns>
    public ApprovalResolution? Cancel(string approvalId, bool timedOut = false)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            return null;
        }

        List<ApprovalResolution>? expired;
        ApprovalResolution? resolution = null;
        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            expired = ExpireDueUnlocked(now);
            int index = FindIndexUnlocked(approvalId);
            if (index >= 0)
            {
                PendingApproval item = _pending[index];
                _pending.RemoveAt(index);
                resolution = new ApprovalResolution(
                    item.ApprovalId,
                    item.CallId,
                    item.Tool,
                    item.EffectiveRisk,
                    timedOut ? ApprovalStatus.TimedOut : ApprovalStatus.Cancelled,
                    Approved: false);
            }
        }

        NotifyExpired(expired);
        if (resolution is not null)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
            Resolved?.Invoke(this, resolution);
        }

        return resolution;
    }

    /// <summary>
    /// Cancels every pending approval that came from <paramref name="connectionId"/>: when the AI client goes away
    /// (Claude closed, server stopped), nobody waits for the answer any more, so the card must not stay on screen.
    /// </summary>
    /// <param name="connectionId">Closed IPC connection identifier.</param>
    /// <returns>The number of approvals cancelled.</returns>
    public int CancelFromConnection(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return 0;
        }

        List<string> ids;
        lock (_gate)
        {
            ids = _pending
                .Where(p => string.Equals(p.OriginConnectionId, connectionId, StringComparison.Ordinal))
                .Select(p => p.ApprovalId)
                .ToList();
        }

        int cancelled = 0;
        foreach (string id in ids)
        {
            if (Cancel(id) is not null)
            {
                cancelled++;
            }
        }

        return cancelled;
    }

    /// <summary>Sweeps and expires any pending approvals whose <see cref="PendingApproval.ExpiresAtUtc"/> has passed.</summary>
    /// <returns>The resolutions of all expired approvals.</returns>
    public IReadOnlyList<ApprovalResolution> ExpireDue()
    {
        List<ApprovalResolution>? expired;
        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            expired = ExpireDueUnlocked(now);
            PruneGrantsUnlocked(now);
        }

        NotifyExpired(expired);
        return expired ?? (IReadOnlyList<ApprovalResolution>)Array.Empty<ApprovalResolution>();
    }

    /// <summary>
    /// Records a single-use grant for an action that the user started in the BIMproxy window itself (the History Undo button): the
    /// click is the approval, so the call must not wait for another one.
    /// </summary>
    /// <param name="callId">Correlation id of the call the window is about to dispatch.</param>
    /// <param name="tool">MCP tool name.</param>
    public void GrantUserInitiated(string callId, string tool)
    {
        if (string.IsNullOrWhiteSpace(callId) || string.IsNullOrWhiteSpace(tool))
        {
            throw new ArgumentException("Call id and tool must not be empty.");
        }

        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            PruneGrantsUnlocked(now);
            _grants[callId] = new GrantedApproval(tool, now + GrantLifetime, null);
        }
    }

    /// <summary>
    /// Atomically consumes a one-shot window approval grant for the specified call and tool.
    /// Returns true at most once per user-approved request.
    /// </summary>
    /// <param name="callId">Correlation id of the call.</param>
    /// <param name="tool">MCP tool name.</param>
    /// <param name="codeHash">SHA-256 of the sealed code of a script (expert mode): the grant must have been issued for exactly this code; null for every other tool.</param>
    /// <returns>True when a valid unconsumed grant existed and has now been consumed.</returns>
    public bool TryConsumeGrant(string callId, string tool, string? codeHash = null)
    {
        if (string.IsNullOrWhiteSpace(callId) || string.IsNullOrWhiteSpace(tool))
        {
            return false;
        }

        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            PruneGrantsUnlocked(now);
            if (_grants.TryGetValue(callId, out GrantedApproval? grant)
                && string.Equals(grant.Tool, tool, StringComparison.Ordinal)
                && string.Equals(grant.CodeHash, codeHash, StringComparison.OrdinalIgnoreCase)
                && now < grant.ExpiresAtUtc)
            {
                _ = _grants.Remove(callId);
                return true;
            }

            return false;
        }
    }

    /// <summary>Returns a snapshot of all currently pending non-expired approvals.</summary>
    /// <returns>Ordered pending approvals (oldest first).</returns>
    public IReadOnlyList<PendingApproval> SnapshotPending()
    {
        List<ApprovalResolution>? expired;
        PendingApproval[] snapshot;
        lock (_gate)
        {
            expired = ExpireDueUnlocked(_utcNow());
            snapshot = _pending.ToArray();
        }

        NotifyExpired(expired);
        return snapshot;
    }

    private int FindIndexUnlocked(string approvalId)
    {
        for (int i = 0; i < _pending.Count; i++)
        {
            if (string.Equals(_pending[i].ApprovalId, approvalId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private List<ApprovalResolution>? ExpireDueUnlocked(DateTimeOffset now)
    {
        List<ApprovalResolution>? expired = null;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            if (_pending[i].ExpiresAtUtc <= now)
            {
                PendingApproval item = _pending[i];
                _pending.RemoveAt(i);
                expired ??= [];
                expired.Add(new ApprovalResolution(
                    item.ApprovalId,
                    item.CallId,
                    item.Tool,
                    item.EffectiveRisk,
                    ApprovalStatus.TimedOut,
                    Approved: false));
            }
        }

        if (expired is not null && expired.Count > 1)
        {
            expired.Reverse();
        }

        return expired;
    }

    private void PruneGrantsUnlocked(DateTimeOffset now)
    {
        if (_grants.Count == 0)
        {
            return;
        }

        List<string>? stale = null;
        foreach (KeyValuePair<string, GrantedApproval> pair in _grants)
        {
            if (pair.Value.ExpiresAtUtc <= now)
            {
                stale ??= [];
                stale.Add(pair.Key);
            }
        }

        if (stale is not null)
        {
            for (int i = 0; i < stale.Count; i++)
            {
                _ = _grants.Remove(stale[i]);
            }
        }
    }

    private void NotifyExpired(List<ApprovalResolution>? expired)
    {
        if (expired is null || expired.Count == 0)
        {
            return;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        for (int i = 0; i < expired.Count; i++)
        {
            Resolved?.Invoke(this, expired[i]);
        }
    }

    private sealed record GrantedApproval(string Tool, DateTimeOffset ExpiresAtUtc, string? CodeHash);
}

/// <summary>Bridge invoked by the BIMproxy window when the user approves or refuses a pending write.</summary>
public interface IApprovalResponder
{
    /// <summary>Records the user's decision and sends it back to the waiting MCP server over IPC.</summary>
    /// <param name="approvalId">Pending approval identifier.</param>
    /// <param name="approved">True when approved; false when refused.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the pending approval was still active and the decision was recorded.</returns>
    Task<bool> DecideAsync(string approvalId, bool approved, CancellationToken cancellationToken);
}

/// <summary>Internal IPC method names for "Approve in Revit" dialog-free round-trips (reuses the existing pipe channel).</summary>
public static class ApprovalProtocol
{
    /// <summary>Server-to-Revit request displaying an approval card in the BIMproxy window without entering Revit's main thread queue.</summary>
    public const string RequestMethod = "bimproxy/approval/request";

    /// <summary>Server-to-Revit request dismissing a pending approval card on timeout or MCP cancellation.</summary>
    public const string CancelMethod = "bimproxy/approval/cancel";

    /// <summary>Revit-to-Server request delivering the user's Approve or Refuse decision.</summary>
    public const string DecideMethod = "bimproxy/approval/decide";

    /// <summary>Marker value in <c>confirmation_required</c> error details indicating that approval waits in the Revit window.</summary>
    public const string RevitApprovalTarget = "revit";
}

/// <summary>Server-to-Revit payload requesting user approval in the BIMproxy window.</summary>
/// <param name="ApprovalId">Unique prompt id.</param>
/// <param name="CallId">Originating call id.</param>
/// <param name="Tool">MCP tool name.</param>
/// <param name="Summary">Technical one-line summary.</param>
/// <param name="CreateCount">Elements created.</param>
/// <param name="ModifyCount">Elements modified.</param>
/// <param name="DeleteCount">Elements deleted.</param>
/// <param name="Reversible">True when automatically reversible.</param>
/// <param name="EffectiveRisk">Effective risk level wire string.</param>
/// <param name="Reason">Optional policy reason.</param>
/// <param name="RequestedAtUtc">UTC timestamp when requested.</param>
/// <param name="ExpiresAtUtc">UTC timestamp when timeout expires.</param>
/// <param name="ClientName">Optional raw MCP client name of the call that asked; absent from older servers.</param>
/// <param name="Code">Optional full code of a script (expert mode): the card lets the user read it before deciding.</param>
/// <param name="Purpose">Optional purpose of a script, written by the AI.</param>
/// <param name="CodeHash">Optional SHA-256 of the sealed code of a script: the user's grant is bound to it.</param>
public sealed record ApprovalRequestMessage(
    string ApprovalId,
    string CallId,
    string Tool,
    string Summary,
    int CreateCount,
    int ModifyCount,
    int DeleteCount,
    bool Reversible,
    string EffectiveRisk,
    string? Reason,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string? ClientName = null,
    string? Code = null,
    string? Purpose = null,
    string? CodeHash = null);

/// <summary>Acknowledgement returned by Revit for <see cref="ApprovalProtocol.RequestMethod"/> and <see cref="ApprovalProtocol.CancelMethod"/>.</summary>
/// <param name="Received">Always true.</param>
public sealed record ApprovalAck(bool Received);

/// <summary>Server-to-Revit payload cancelling a pending approval card.</summary>
/// <param name="ApprovalId">Prompt id to dismiss.</param>
/// <param name="Reason"><c>timeout</c> or <c>cancelled</c>.</param>
public sealed record ApprovalCancelMessage(string ApprovalId, string Reason);

/// <summary>Revit-to-Server payload reporting the user's Approve or Refuse click.</summary>
/// <param name="ApprovalId">Prompt id.</param>
/// <param name="Approved">True when approved; false when refused.</param>
public sealed record ApprovalDecisionMessage(string ApprovalId, bool Approved);

/// <summary>Acknowledgement returned by the server for <see cref="ApprovalProtocol.DecideMethod"/>.</summary>
/// <param name="Accepted">True when the server matched an active waiting approval.</param>
public sealed record ApprovalDecisionAck(bool Accepted);

/// <summary>Source-generated JSON context for approval mode IPC payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ApprovalRequestMessage))]
[JsonSerializable(typeof(ApprovalAck))]
[JsonSerializable(typeof(ApprovalCancelMessage))]
[JsonSerializable(typeof(ApprovalDecisionMessage))]
[JsonSerializable(typeof(ApprovalDecisionAck))]
public sealed partial class ApprovalJsonContext : JsonSerializerContext;
