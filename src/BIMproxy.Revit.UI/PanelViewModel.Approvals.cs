// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>Approval mode part of the view model: interactive ApprovalCard wired to <see cref="ApprovalStateMachine"/>.</summary>
public sealed partial class PanelViewModel
{
    private ApprovalStateMachine? _approvalStateMachine;
    private IApprovalResponder? _approvalResponder;
    private ICommand? _approvePendingCommand;
    private ICommand? _refusePendingCommand;
    private bool _isDecidingApproval;
    private bool _lastReportedPendingApproval;

    /// <summary>Gets a value indicating whether an approval request is currently waiting on the user in the BIMproxy window.</summary>
    public bool HasPendingApproval => _approvalStateMachine?.ActiveApproval is not null;

    /// <summary>Gets the currently displayed pending approval, or null when none is waiting.</summary>
    public PendingApproval? ActiveApproval => _approvalStateMachine?.ActiveApproval;

    /// <summary>Gets the localized title for the active pending approval card.</summary>
    public string PendingApprovalTitle => ActiveApproval is { } pending
        ? UiStrings.Format("Approval_CardTitle", UiStrings.ToolActiveLabel(pending.Tool))
        : string.Empty;

    /// <summary>Gets the localized summary (what and how many) for the active pending approval card.</summary>
    public string PendingApprovalSummary
    {
        get
        {
            PendingApproval? pending = ActiveApproval;
            if (pending is null)
            {
                return string.Empty;
            }

            // A script shows the purpose the AI gave (in the user's language of notes), never a fixed English sentence.
            if (pending.Code is not null && !string.IsNullOrWhiteSpace(pending.Purpose))
            {
                return UiStrings.ScriptApprovalSummary(pending.Purpose!, pending.Reason, pending.Code);
            }

            string counts = UiStrings.ImpactSentence(pending.CreateCount, pending.ModifyCount, pending.DeleteCount);
            return counts.Length > 0 ? counts : pending.Summary;
        }
    }

    /// <summary>Gets the full code of the script waiting for approval, or null when the pending request is not a script.</summary>
    public string? PendingApprovalCode => ActiveApproval?.Code;

    /// <summary>Gets the label of the link that shows the code of a script waiting for approval.</summary>
    public string ApprovalShowCodeLabel => UiStrings.Get("Overlay_ShowCode");

    /// <summary>Gets the label of the link that hides the code of a script waiting for approval.</summary>
    public string ApprovalHideCodeLabel => UiStrings.Get("Overlay_HideCode");

    /// <summary>Gets the localized metadata line (reversibility, risk, and remaining timeout) for the active pending approval card.</summary>
    public string PendingApprovalMeta
    {
        get
        {
            PendingApproval? pending = ActiveApproval;
            if (pending is null)
            {
                return string.Empty;
            }

            TimeSpan remainingTime = _approvalStateMachine!.RemainingTime;
            int remainingSeconds = Math.Max(1, (int)Math.Ceiling(remainingTime.TotalSeconds));
            string expires = UiStrings.Format("Approval_ExpiresIn", remainingSeconds);
            if (pending.Code is not null)
            {
                // Revit's own Undo reverts a script that changed the model: do not say it cannot be undone.
                return string.Format(CultureInfo.CurrentCulture, "{0} · {1}", UiStrings.Get("Approval_ScriptMeta"), expires);
            }

            string reversibility = pending.Reversible
                ? UiStrings.Get("Approval_Reversible")
                : UiStrings.Get("Approval_NotReversible");
            string risk = pending.EffectiveRisk.ToLowerInvariant() switch
            {
                "destructive" => UiStrings.Get("Approval_RiskDestructive"),
                "script" => UiStrings.Get("Approval_RiskScript"),
                _ => UiStrings.Get("Approval_RiskWrite"),
            };
            TimeSpan remaining = _approvalStateMachine!.RemainingTime;
            int seconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
            string countdown = UiStrings.Format("Approval_ExpiresIn", seconds);
            return string.Format(CultureInfo.CurrentCulture, "{0} · {1} · {2}", reversibility, risk, countdown);
        }
    }

    /// <summary>Gets the command invoked by the Approve button (or Enter key on the approval card).</summary>
    public ICommand ApprovePendingCommand =>
        _approvePendingCommand ??= new RelayCommand(
            () => _ = DecideActiveApprovalAsync(approved: true, CancellationToken.None),
            () => HasPendingApproval && !_isDecidingApproval);

    /// <summary>Gets the command invoked by the Refuse button (or Esc key on the approval card).</summary>
    public ICommand RefusePendingCommand =>
        _refusePendingCommand ??= new RelayCommand(
            () => _ = DecideActiveApprovalAsync(approved: false, CancellationToken.None),
            () => HasPendingApproval && !_isDecidingApproval);

    /// <summary>Attaches the approval state machine and IPC responder.</summary>
    /// <param name="stateMachine">Pending approval state machine.</param>
    /// <param name="responder">IPC decision responder.</param>
    public void AttachApprovals(ApprovalStateMachine stateMachine, IApprovalResponder responder)
    {
        if (_approvalStateMachine is not null)
        {
            _approvalStateMachine.StateChanged -= OnApprovalsStateChanged;
        }

        _approvalStateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
        _approvalResponder = responder ?? throw new ArgumentNullException(nameof(responder));
        _approvalStateMachine.StateChanged += OnApprovalsStateChanged;
        _lastReportedPendingApproval = HasPendingApproval;
        NotifyApprovalState();
    }

    /// <summary>Approves the currently displayed pending approval (same code path as clicking Approve).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when a pending approval was approved.</returns>
    public Task<bool> ApproveActiveAsync(CancellationToken cancellationToken) =>
        DecideActiveApprovalAsync(approved: true, cancellationToken);

    /// <summary>Refuses the currently displayed pending approval (same code path as clicking Refuse).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when a pending approval was refused.</returns>
    public Task<bool> RefuseActiveAsync(CancellationToken cancellationToken) =>
        DecideActiveApprovalAsync(approved: false, cancellationToken);

    /// <summary>Decides one specific pending approval (a card of the overlay stack).</summary>
    /// <param name="approvalId">Identifier of the pending approval.</param>
    /// <param name="approved">True to approve, false to refuse.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the decision was sent and accepted.</returns>
    public Task<bool> DecideApprovalAsync(string approvalId, bool approved, CancellationToken cancellationToken) =>
        DecideApprovalCoreAsync(approvalId, approved, cancellationToken);

    private async Task<bool> DecideActiveApprovalAsync(bool approved, CancellationToken cancellationToken)
    {
        PendingApproval? active = _approvalStateMachine?.ActiveApproval;
        return active is not null && await DecideApprovalCoreAsync(active.ApprovalId, approved, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> DecideApprovalCoreAsync(string approvalId, bool approved, CancellationToken cancellationToken)
    {
        if (_disposed || _isDecidingApproval || _approvalResponder is null || string.IsNullOrEmpty(approvalId))
        {
            return false;
        }

        _isDecidingApproval = true;
        await _dispatcher.InvokeAsyncSafe(RaiseApprovalCommandsCanExecute).ConfigureAwait(true);

        bool decided;
        try
        {
            decided = await _approvalResponder.DecideAsync(approvalId, approved, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // UI boundary: never crash WPF if IPC decision dispatch fails unexpectedly.
        catch (Exception)
#pragma warning restore CA1031
        {
            decided = false;
        }

        await _dispatcher.InvokeAsyncSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            _isDecidingApproval = false;
            _lastReportedPendingApproval = HasPendingApproval;
            NotifyApprovalState();
            if (decided)
            {
                ShowToast(UiStrings.Get(approved ? "Approval_ApprovedToast" : "Approval_RefusedToast"));
                if (!approved)
                {
                    _ = RefreshHistoryAsync();
                }
            }
        }).ConfigureAwait(true);

        return decided;
    }

    private void RefreshApprovalCountdown()
    {
        if (_approvalStateMachine is null)
        {
            return;
        }

        _ = _approvalStateMachine.ExpireDue();
        bool hasPending = _approvalStateMachine.ActiveApproval is not null;
        if (hasPending || _lastReportedPendingApproval)
        {
            _lastReportedPendingApproval = hasPending;
            NotifyApprovalState();
        }
    }

    private void DisposeApprovals()
    {
        if (_approvalStateMachine is not null)
        {
            _approvalStateMachine.StateChanged -= OnApprovalsStateChanged;
        }
    }

    private void OnApprovalsStateChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            _lastReportedPendingApproval = HasPendingApproval;
            NotifyApprovalState();
        });

    private void NotifyApprovalState()
    {
        OnPropertyChanged(nameof(HasPendingApproval));
        OnPropertyChanged(nameof(ActiveApproval));
        OnPropertyChanged(nameof(PendingApprovalTitle));
        OnPropertyChanged(nameof(PendingApprovalSummary));
        OnPropertyChanged(nameof(PendingApprovalMeta));
        OnPropertyChanged(nameof(PendingApprovalCode));
        OnPropertyChanged(nameof(NeedsYouCode));
        OnPropertyChanged(nameof(HasNeedsYou));
        OnPropertyChanged(nameof(NeedsYouTitle));
        OnPropertyChanged(nameof(NeedsYouSummary));
        OnPropertyChanged(nameof(NeedsYouMeta));
        OnPropertyChanged(nameof(NeedsYouHasDecisionButtons));
        OnPropertyChanged(nameof(ApprovalsCount));
        OnPropertyChanged(nameof(HasApprovalsBadge));
        OnPropertyChanged(nameof(NavStatusAutomation));
        RaiseApprovalCommandsCanExecute();
        NotifyHeadlineAndRibbon();
    }

    private void RaiseApprovalCommandsCanExecute()
    {
        (_approvePendingCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (_refusePendingCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }
}
