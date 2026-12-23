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

/// <summary>Settings for optional "Approve in Revit" mode (docs/adr/0007-permissions-thresholds.md §5).</summary>
/// <summary>Which destructive calls the Revit card approves when destructive approval is on.</summary>
public enum ApprovalDestructiveScope
{
    /// <summary>
    /// Every deletion of an element the session did not create, every call of a tool declared destructive, and every
    /// change that needs a human. The default of a new install since 0.4.1.
    /// </summary>
    All = 0,

    /// <summary>
    /// Only what needs a human: above the delete or modify thresholds (elements the session created not counted), views,
    /// sheets, levels and families, and always-confirm operations such as the purge. Deleting a few of the AI's own
    /// elements runs freely (journaled, undoable).
    /// </summary>
    NeedsHuman = 1,
}

/// <param name="Enabled">Approval in Revit on</param>
/// <param name="Write">Ordinary writes go to the card</param>
/// <param name="Destructive">Destructive changes go to the card (see <paramref name="DestructiveScope"/>)</param>
/// <param name="Script">Scripts go to the card</param>
/// <param name="DestructiveScope">Which destructive calls go to the card</param>
public sealed record ApprovalModeSettings(
    bool Enabled = false,
    bool Write = false,
    bool Destructive = true,
    bool Script = true,
    ApprovalDestructiveScope DestructiveScope = ApprovalDestructiveScope.NeedsHuman)
{
    /// <summary>Default approval timeout before an unanswered request fails with <c>confirmation_declined</c> (2 minutes).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Settings of a new install (no settings file): every deletion of an existing element, large changes and scripts wait
    /// for the user's click in Revit; ordinary writes and the deletion of the session's own elements do not (ADR 0007).
    /// </summary>
    public static ApprovalModeSettings Default { get; } = new(Enabled: true, DestructiveScope: ApprovalDestructiveScope.All);

    /// <summary>
    /// What a settings file without an approval section means: it was written before approval in Revit was on by default,
    /// so it keeps the behaviour it had (off). An upgrade never changes what the user had.
    /// </summary>
    public static ApprovalModeSettings Legacy { get; } = new(Enabled: false, Write: true, Destructive: true, Script: true, DestructiveScope: ApprovalDestructiveScope.All);

    /// <summary>
    /// Returns whether a write goes to the Revit card: its effective risk is approved there (a destructive call only when
    /// the scope is All or it needs a human), or it needs a human (<paramref name="needsHuman"/>: a threshold, an
    /// always-confirm operation, a sensitive deletion) and destructive changes are approved there.
    /// </summary>
    public bool RequiresApproval(RiskLevel effectiveRisk, bool needsHuman)
    {
        if (!Enabled)
        {
            return false;
        }

        if (needsHuman && Destructive)
        {
            return true;
        }

        return effectiveRisk == RiskLevel.Destructive
            ? Destructive && DestructiveScope == ApprovalDestructiveScope.All
            : RequiresApproval(effectiveRisk);
    }

    /// <summary>Returns whether a write operation with the specified effective risk requires approval in the BIMproxy window.</summary>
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

    /// <summary>
    /// Gets the raw MCP client name of the call that asked (shown through <c>ClientDisplayName</c>), or null when
    /// unknown.
    /// </summary>
    public string? ClientName { get; init; }

    /// <summary>
    /// Gets a value indicating whether Revit's own Undo (Ctrl+Z) reverts the change although BIMproxy cannot: a deletion
    /// in the model, not a saved or overwritten file.
    /// </summary>
    public bool UndoInRevit { get; init; }

    /// <summary>Gets the full C# code of a script waiting for approval (expert mode, ADR 0027), or null for any other request.</summary>
    public string? Code { get; init; }

    /// <summary>Gets the purpose the AI gave to a script waiting for approval, or null.</summary>
    public string? Purpose { get; init; }

    /// <summary>Gets the SHA-256 of the sealed code of a script waiting for approval: the grant is bound to it.</summary>
    public string? CodeHash { get; init; }

    /// <summary>Gets the name of the saved script module the card is about, or null.</summary>
    public string? Module { get; init; }

    /// <summary>Gets the date the user approved the module that is run (null for a save), or null.</summary>
    public DateTimeOffset? ModuleApprovedAtUtc { get; init; }

    /// <summary>Converts an IPC request message into a <see cref="PendingApproval"/>.</summary>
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
            UndoInRevit = message.UndoInRevit,
            Code = message.Code,
            Purpose = message.Purpose,
            CodeHash = message.CodeHash,
            Module = message.Module,
            ModuleApprovedAtUtc = message.ModuleApprovedAtUtc,
        };
    }
}

/// <summary>Final outcome recorded when a <see cref="PendingApproval"/> leaves the <see cref="ApprovalStatus.Pending"/> state.</summary>
public sealed record ApprovalResolution(
    string ApprovalId,
    string CallId,
    string Tool,
    string EffectiveRisk,
    ApprovalStatus Status,
    bool Approved);

/// <summary>Pure, thread-safe, clock-injected state machine for "Approve in Revit" requests.</summary>
public sealed class ApprovalStateMachine
{
    /// <summary>Maximum lifetime of an unconsumed single-use approval grant.</summary>
    public static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly List<PendingApproval> _pending = [];
    private readonly Dictionary<string, GrantedApproval> _grants = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance.</summary>
    /// <param name="utcNow">Optional UTC clock for deterministic unit tests</param>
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

    /// <summary>Resolves a pending approval with the user's decision (Approve or Refuse).</summary>
    /// <param name="approvalId">Identifier of the pending approval</param>
    /// <param name="approved">True to approve, false to refuse</param>
    /// <returns>The terminal resolution when the approval was still pending and not expired</returns>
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
    /// <param name="approvalId">Identifier of the pending approval</param>
    /// <param name="timedOut">True when the 2-minute approval timeout elapsed; false for cancellation</param>
    /// <returns>The terminal resolution when the approval was still pending</returns>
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
    /// Records a single-use grant for an action that the user started in the BIMproxy window itself (the History Undo
    /// button): the click is the approval, so the call must not wait for another one.
    /// </summary>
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

    /// <summary>Atomically consumes a one-shot window approval grant for the specified call and tool.</summary>
    /// <param name="callId">Correlation id of the call.</param>
    /// <param name="tool">MCP tool name.</param>
    /// <param name="codeHash">
    /// SHA-256 of the sealed code of a script (expert mode): the grant must have been issued for exactly this code;
    /// null for every other tool.
    /// </param>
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
    Task<bool> DecideAsync(string approvalId, bool approved, CancellationToken cancellationToken);
}

/// <summary>Internal IPC method names for "Approve in Revit" dialog-free round-trips (reuses the existing pipe channel).</summary>
public static class ApprovalProtocol
{
    /// <summary>
    /// Server-to-Revit request displaying an approval card in the BIMproxy window without entering Revit's main
    /// thread queue.
    /// </summary>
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
/// <param name="Module">Optional name of a saved script module: the card of a run (with <paramref name="ModuleApprovedAtUtc"/>) or of a save (without it)</param>
/// <param name="ModuleApprovedAtUtc">Optional date the user approved the module that is run, unchanged</param>
/// <param name="UndoInRevit">True when Revit's own Undo (Ctrl+Z) reverts the change although BIMproxy cannot</param>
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
    string? CodeHash = null,
    string? Module = null,
    DateTimeOffset? ModuleApprovedAtUtc = null,
    bool UndoInRevit = false);

/// <summary>
/// Acknowledgement returned by Revit for <see cref="ApprovalProtocol.RequestMethod"/> and <see
/// cref="ApprovalProtocol.CancelMethod"/>.
/// </summary>
public sealed record ApprovalAck(bool Received);

/// <summary>Server-to-Revit payload cancelling a pending approval card.</summary>
public sealed record ApprovalCancelMessage(string ApprovalId, string Reason);

/// <summary>Revit-to-Server payload reporting the user's Approve or Refuse click.</summary>
public sealed record ApprovalDecisionMessage(string ApprovalId, bool Approved);

/// <summary>Acknowledgement returned by the server for <see cref="ApprovalProtocol.DecideMethod"/>.</summary>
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
