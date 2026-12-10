// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.Themes;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI.Overlay;

/// <summary>What the overlay shows right now (read by the Debug integration tests).</summary>
/// <param name="MenuOpen">Whether the menu flyout is open.</param>
/// <param name="PillVisible">Whether the pill window is on screen.</param>
/// <param name="PillKind">Kind of the pill model (working, pending, attention) or empty.</param>
/// <param name="PillLabel">Label of the pill model or empty.</param>
/// <param name="ApprovalCards">Number of approval cards on screen.</param>
public sealed record OverlayState(bool MenuOpen, bool PillVisible, string PillKind, string PillLabel, int ApprovalCards);

/// <summary>
/// One anchor at the top-right of the active Revit view: the menu flyout of the ribbon button, or the floating pill with
/// the approval cards under it. Never from a background thread: everything runs on the Revit main thread (UI dispatcher).
/// </summary>
public sealed class OverlayController : IDisposable
{
    /// <summary>Key under which the add-in publishes the "toggle the menu" action for the ribbon command (same in the loader).</summary>
    public const string ToggleMenuKey = "BIMproxy.Overlay.ToggleMenu";

    private const double OverlayWidthDip = 320;
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan AnchorInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan OpeningGrace = TimeSpan.FromMilliseconds(350);

    private readonly PanelViewModel _viewModel;
    private readonly IActivityFeed _feed;
    private readonly ThemeManager _themeManager;
    private readonly Dispatcher _dispatcher;
    private readonly OverlayAnchorReader _anchor;
    private readonly IntPtr _mainWindow;
    private readonly OverlayScheduler _queue = new(() => DateTimeOffset.UtcNow);
    private IPendingPillSource? _pendingSource;
    private PendingPillCoordinator? _pending;
    private readonly OverlayViewModel _stackModel = new();
    private readonly DispatcherTimer _timer;

    private OverlayWindow? _pillWindow;
    private OverlayWindow? _menuWindow;
    private OverlayStackView? _stackView;
    private bool _focusScriptCard;
    private OverlayMenuView? _menuView;
    private DateTimeOffset _lastAnchorRequest = DateTimeOffset.MinValue;
    private DateTimeOffset _menuClosedByFocusLoss = DateTimeOffset.MinValue;
    private DateTimeOffset _menuOpenedAt = DateTimeOffset.MinValue;
    private string _pillKey = string.Empty;
    private string _approvalKey = string.Empty;
    private readonly HashSet<string> _seenApprovals = new(StringComparer.Ordinal);
    private bool _graceReactivated;
    private bool _menuOpen;
    private bool _started;
    private bool _disposed;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="viewModel">Shared BIMproxy view model.</param>
    /// <param name="feed">Activity feed.</param>
    /// <param name="themeManager">Theme manager.</param>
    /// <param name="dispatcher">UI dispatcher (Revit main thread).</param>
    /// <param name="anchor">Reader of the anchor area.</param>
    /// <param name="mainWindow">Handle of the Revit main window (owner of the overlay windows).</param>
    public OverlayController(
        PanelViewModel viewModel,
        IActivityFeed feed,
        ThemeManager themeManager,
        Dispatcher dispatcher,
        OverlayAnchorReader anchor,
        IntPtr mainWindow)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _feed = feed ?? throw new ArgumentNullException(nameof(feed));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _anchor = anchor ?? throw new ArgumentNullException(nameof(anchor));
        _mainWindow = mainWindow;
        _timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TickInterval };
        _timer.Tick += (_, _) => UiDispatch.RunGuarded(Tick);
        _stackModel.IsReducedMotion = _themeManager.IsReducedMotion;
    }

    /// <summary>Gets a value indicating whether the menu is open.</summary>
    public bool IsMenuOpen => _menuOpen;

    /// <summary>Starts listening to the activity feed, the approvals and the anchor.</summary>
    public void Start()
    {
        if (_started || _disposed)
        {
            return;
        }

        _started = true;
        _feed.ActivityChanged += OnActivityChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _anchor.Updated += OnAnchorUpdated;
        _themeManager.ReducedMotionChanged += OnReducedMotionChanged;
        _anchor.Request();
    }

    /// <summary>
    /// Hands the pending-changes engine to the pill (next to <c>AttachUndo</c>): without it the pill never shows the Pending
    /// and Attention states of a set. Call it once, on the Revit main thread.
    /// </summary>
    /// <param name="source">The pending-changes engine.</param>
    public void AttachPending(IPendingPillSource source)
    {
        if (_disposed || _pendingSource is not null)
        {
            return;
        }

        _pendingSource = source ?? throw new ArgumentNullException(nameof(source));
        _pending = new PendingPillCoordinator(source, _queue);
        _pending.SetActiveDocument(_anchor.ActiveDocumentId);
        source.Changed += OnPendingChanged;
        if (_started)
        {
            _anchor.Request();
        }

        Kick();
    }

    /// <summary>Asks Revit for a new anchor reading (a view was activated, for example).</summary>
    public void RefreshAnchor()
    {
        if (!_disposed)
        {
            _anchor.Request();
        }
    }

    /// <summary>Opens the menu, or closes it when it is open (the ribbon button).</summary>
    public void ToggleMenu()
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            ToggleMenuCore();
        }
        else
        {
            _dispatcher.BeginInvokeSafe(ToggleMenuCore);
        }
    }

    /// <summary>Gets what the overlay shows now.</summary>
    /// <returns>The state.</returns>
    public OverlayState GetState() => _dispatcher.CheckAccess() ? ReadState() : _dispatcher.Invoke(ReadState);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        if (_started)
        {
            _feed.ActivityChanged -= OnActivityChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _anchor.Updated -= OnAnchorUpdated;
            _themeManager.ReducedMotionChanged -= OnReducedMotionChanged;
        }

        if (_pendingSource is not null)
        {
            _pendingSource.Changed -= OnPendingChanged;
        }

        if (_stackView is not null)
        {
            _stackView.HoverChanged -= OnStackHoverChanged;
        }

        if (_menuView is not null)
        {
            _menuView.ActionInvoked -= OnMenuActionInvoked;
        }

        if (_menuWindow is not null)
        {
            _menuWindow.Deactivated -= OnMenuDeactivated;
            _menuWindow.EscapePressed -= OnMenuEscape;
        }

        _pillWindow?.Close();
        _menuWindow?.Close();
        _pillWindow = null;
        _menuWindow = null;
    }

    private OverlayState ReadState() => new(
        _menuOpen,
        _pillWindow is { IsVisible: true },
        _stackModel.HasPill ? _stackModel.PillKind.ToString() : string.Empty,
        _stackModel.HasPill ? _stackModel.PillLabel : string.Empty,
        _pillWindow is { IsVisible: true } ? _stackModel.Approvals.Count : 0);

    private void OnActivityChanged(object? sender, ActivityEvent e) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (!_disposed && _queue.OnActivity(e))
            {
                Kick();
            }
        });

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PanelViewModel.ActiveApproval) or nameof(PanelViewModel.HasPendingApproval))
        {
            Kick();
        }
    }

    // The set of a document changed (any thread): the pill follows it on the main thread, for the active document only.
    private void OnPendingChanged(object? sender, string documentId) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (!_disposed && _pending is not null && _pending.OnChanged(documentId))
            {
                Kick();
            }
        });

    private void OnAnchorUpdated(object? sender, EventArgs e)
    {
        // The anchor reading ran on the main thread inside a Revit API context and also read the active document id.
        if (_pending is not null && _pending.SetActiveDocument(_anchor.ActiveDocumentId))
        {
            Kick();
        }

        Reposition();
    }

    private void OnReducedMotionChanged(object? sender, bool reduced) => _stackModel.IsReducedMotion = reduced;

    private void Kick()
    {
        if (_disposed)
        {
            return;
        }

        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }

        Tick();
    }

    private void Tick()
    {
        if (_disposed)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyList<PendingApproval> approvals = _viewModel.SnapshotPendingApprovals();
        _queue.PendingApprovals = approvals.Count;
        bool wantsAnchor = _menuOpen || _queue.IsBusy;
        if (wantsAnchor && now - _lastAnchorRequest >= AnchorInterval)
        {
            _lastAnchorRequest = now;
            _anchor.Request();
        }

        // An approval that arrives while the menu is open closes the menu: the user must see it.
        bool newApproval = false;
        foreach (PendingApproval approval in approvals)
        {
            newApproval |= _seenApprovals.Add(approval.ApprovalId);
        }

        _seenApprovals.RemoveWhere(id => !approvals.Any(a => string.Equals(a.ApprovalId, id, StringComparison.Ordinal)));
        if (_menuOpen && newApproval)
        {
            CloseMenu(byFocusLoss: false, kick: false);
        }

        // The stack keeps updating while the menu is open (cards sit right below the menu).
        UpdateStack(approvals);

        Reposition();
        if (!_menuOpen && !_queue.IsBusy)
        {
            _timer.Stop();
        }
    }

    private void UpdateStack(IReadOnlyList<PendingApproval> approvals)
    {
        OverlayPill? pill = _queue.Current;
        string pillKey = pill is null ? string.Empty : DescribeKey(pill) + (_viewModel.IsLiveViewOn ? "|live" : string.Empty);
        if (!string.Equals(pillKey, _pillKey, StringComparison.Ordinal))
        {
            _pillKey = pillKey;

            // A new pill starts with running timers, even if the pointer was over the previous one.
            _queue.SetHovered(false);
            ApplyPill(pill);
        }

        (int visible, int more) = OverlayScheduler.StackApprovals(approvals.Count);
        var keyBuilder = new System.Text.StringBuilder();
        for (int i = 0; i < visible; i++)
        {
            _ = keyBuilder.Append(approvals[i].ApprovalId).Append('|');
        }

        _ = keyBuilder.Append(more.ToString(CultureInfo.InvariantCulture));
        string approvalKey = keyBuilder.ToString();
        if (!string.Equals(approvalKey, _approvalKey, StringComparison.Ordinal))
        {
            _approvalKey = approvalKey;
            HashSet<string> shown = _stackModel.Approvals.Select(a => a.ApprovalId).ToHashSet(StringComparer.Ordinal);
            _stackModel.Approvals.Clear();
            for (int i = 0; i < visible; i++)
            {
                OverlayApprovalItem card = BuildApprovalCard(approvals[i]);
                _stackModel.Approvals.Add(card);

                // A script to read needs the keyboard too: the first such card that appears gets the focus once.
                _focusScriptCard |= card.HasCode && !shown.Contains(card.ApprovalId);
            }

            _stackModel.MoreText = more > 0 ? UiStrings.Format("Overlay_MoreApprovals", more) : string.Empty;
            _stackModel.NotifyContentChanged();
        }
    }

    private static string DescribeKey(OverlayPill pill) =>
        string.Join(
            "|",
            pill.Kind,
            pill.CallId,
            pill.Reason,
            pill.IsUndoingAll,
            pill.ElementCount.ToString(CultureInfo.InvariantCulture),
            pill.ProgressCurrent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    private void ApplyPill(OverlayPill? pill)
    {
        string callId = pill?.CallId ?? string.Empty;
        ICommand? showElements = _pending is not null && _viewModel.IsLiveViewOn
            ? new RelayCommand(() => _ = ShowPendingElementsAsync())
            : null;
        var actions = new PillActions(
            Keep: new RelayCommand(KeepPending),
            UndoAll: new RelayCommand(() => _ = UndoAllPendingAsync()),
            Details: new RelayCommand(() =>
            {
                _queue.Dismiss();
                _viewModel.OpenCallDetails(callId);
                Kick();
            }),
            ShowElements: showElements,
            Workshared: _anchor.ActiveDocumentIsWorkshared);
        PillPresenter.Apply(_stackModel, pill, actions);
    }

    private void KeepPending()
    {
        _pending?.Keep();
        Kick();
    }

    private async Task UndoAllPendingAsync()
    {
        if (_pending is null)
        {
            return;
        }

        // The pill is Working, with no button, as soon as the call starts: a second click is not possible.
        Task running = _pending.UndoAllAsync(CancellationToken.None);
        Kick();
        await running.ConfigureAwait(true);
        Kick();
    }

    private async Task ShowPendingElementsAsync()
    {
        if (_pending?.Current is { } set)
        {
            _ = await _viewModel.HighlightPendingAsync(set.DocumentId, set.UniqueIds).ConfigureAwait(true);
        }
    }

    private OverlayApprovalItem BuildApprovalCard(PendingApproval pending)
    {
        string counts = UiStrings.ImpactSentence(pending.CreateCount, pending.ModifyCount, pending.DeleteCount);
        // A natural sentence of what will happen; the technical summary of the tool only when there is no count.
        string summary = pending.Code is not null && !string.IsNullOrWhiteSpace(pending.Purpose)
            ? UiStrings.ScriptApprovalSummary(pending.Purpose!, pending.Reason, pending.Code)
            : counts.Length > 0 ? counts : pending.Summary;
        string id = pending.ApprovalId;
        return new OverlayApprovalItem(
            id,
            UiStrings.ToolActiveLabel(pending.Tool),
            summary,
            UiStrings.Format("Overlay_RequestedBy", ClientDisplayName.From(pending.ClientName, UiStrings.Get("Access_DefaultClient"))),
            UiStrings.Get("Overlay_Allow"),
            UiStrings.Get("Overlay_Refuse"),
            new RelayCommand(() => _ = DecideAsync(id, approved: true)),
            new RelayCommand(() => _ = DecideAsync(id, approved: false)))
        {
            Code = pending.Code,
            ShowCodeLabel = UiStrings.Get("Overlay_ShowCode"),
            HideCodeLabel = UiStrings.Get("Overlay_HideCode"),
        };
    }

    private async Task DecideAsync(string approvalId, bool approved)
    {
        _ = await _viewModel.DecideApprovalAsync(approvalId, approved, System.Threading.CancellationToken.None).ConfigureAwait(true);
        Kick();
    }

    private void ToggleMenuCore()
    {
        if (_menuOpen)
        {
            CloseMenu(byFocusLoss: false);
            return;
        }

        // Clicking the ribbon button while the menu is open first takes the focus away (closing the menu), then runs the
        // command: that click was meant to close it, so it does not reopen it.
        if (DateTimeOffset.UtcNow - _menuClosedByFocusLoss < ReopenGuard)
        {
            return;
        }

        OpenMenu();
    }

    private void OpenMenu()
    {
        if (_menuWindow is null)
        {
            _menuView = new OverlayMenuView { DataContext = _viewModel };
            _menuView.ActionInvoked += OnMenuActionInvoked;
            _menuWindow = new OverlayWindow(_menuView, _themeManager, noActivate: false);
            _menuWindow.SetRevitOwner(_mainWindow);
            _menuWindow.Deactivated += OnMenuDeactivated;
            _menuWindow.EscapePressed += OnMenuEscape;
        }

        _menuOpen = true;
        _menuOpenedAt = DateTimeOffset.UtcNow;
        _graceReactivated = false;
        _viewModel.AcknowledgeErrors();
        _viewModel.NotifyMenuState();
        _anchor.Request();

        // Reposition shows the menu once a fresh anchor is known (or after the 2 s timeout, with the fallback place).
        Reposition();
        Kick();
    }

    private void OnMenuActionInvoked(object? sender, EventArgs e) => CloseMenu(byFocusLoss: false);

    private void OnMenuEscape(object? sender, EventArgs e) => CloseMenu(byFocusLoss: false);

    private void OnMenuDeactivated(object? sender, EventArgs e)
    {
        if (!_menuOpen)
        {
            return;
        }

        // Revit may take the focus back right after the ribbon command returns: that is not the user clicking away. Take it
        // back once, and only while the foreground window is still the Revit main window.
        if (DateTimeOffset.UtcNow - _menuOpenedAt < OpeningGrace
            && !_graceReactivated
            && NativeMethods.GetForegroundWindow() == _mainWindow)
        {
            _graceReactivated = true;
            _dispatcher.BeginInvokeSafe(() =>
            {
                _ = _menuWindow?.Activate();
            });
            return;
        }

        CloseMenu(byFocusLoss: true);
    }

    private void CloseMenu(bool byFocusLoss, bool kick = true)
    {
        if (!_menuOpen)
        {
            return;
        }

        _menuOpen = false;
        if (byFocusLoss)
        {
            _menuClosedByFocusLoss = DateTimeOffset.UtcNow;
        }

        _menuWindow?.HideOverlay();
        if (kick)
        {
            Kick();
        }
    }

    private void EnsurePillWindow()
    {
        if (_pillWindow is not null)
        {
            return;
        }

        _stackView = new OverlayStackView { DataContext = _stackModel };
        _stackView.HoverChanged += OnStackHoverChanged;
        _pillWindow = new OverlayWindow(_stackView, _themeManager, noActivate: true);
        _pillWindow.SetRevitOwner(_mainWindow);
    }

    private void OnStackHoverChanged(object? sender, bool hovered) => _queue.SetHovered(hovered);

    private void Reposition()
    {
        if (_disposed)
        {
            return;
        }

        AnchorSnapshot? resolved = ResolveAnchor();
        if (resolved is null)
        {
            // The first reading is on its way: nothing is shown or moved until it arrives (no jump from the fallback place).
            return;
        }

        AnchorSnapshot anchor = resolved;
        bool anchored = anchor.HasArea && !anchor.IsMinimized;
        if (_menuOpen && !anchored)
        {
            // Hidden for lack of an anchor: the menu is no longer open.
            _menuOpen = false;
            _menuWindow?.HideOverlay();
        }

        if (_menuOpen && _menuWindow is not null)
        {
            bool firstShow = !_menuWindow.IsVisible;
            Place(_menuWindow, anchor, 0);
            _menuWindow.ShowOverlay();
            Place(_menuWindow, anchor, 0);
            if (firstShow)
            {
                // The menu takes the focus when it appears, which can be after the first fresh reading arrived.
                _ = _menuWindow.Activate();
            }

            // Pending approvals stay visible, right below the menu.
            if (_stackModel.Approvals.Count > 0)
            {
                EnsurePillWindow();
                OverlayWindow below = _pillWindow!;
                double scale = _menuWindow.Scale;
                Place(below, anchor, (_menuWindow.ActualHeight + 8) * scale);
                below.ShowOverlay();
                Place(below, anchor, (_menuWindow.ActualHeight + 8) * scale);
                FocusScriptCardIfNeeded(below);
            }
            else
            {
                _pillWindow?.HideOverlay();
            }

            return;
        }

        bool wantsPill = _stackModel.HasPill || _stackModel.Approvals.Count > 0;
        if (!wantsPill || !anchored)
        {
            _pillWindow?.HideOverlay();
            return;
        }

        EnsurePillWindow();
        OverlayWindow window = _pillWindow!;
        Place(window, anchor, 0);
        window.ShowOverlay();
        Place(window, anchor, 0);
        FocusScriptCardIfNeeded(window);
    }

    private void FocusScriptCardIfNeeded(OverlayWindow window)
    {
        if (!_focusScriptCard)
        {
            return;
        }

        _focusScriptCard = false;
        window.ActivateForKeyboard(() => _stackView?.FocusFirstCard());
    }

    // The API reading when it is recent; otherwise the main window rectangle through Win32 on the handle cached at start-up
    // (no Revit API call), so approval cards are visible even while Revit is busy or a modal dialog is open.
    // Null while a requested reading has not arrived yet (at most the documented 2 s): the caller waits.
    private AnchorSnapshot? ResolveAnchor()
    {
        AnchorDecision decision = OverlayPlacement.Decide(_anchor.LatestReadAt, _anchor.PendingSince, DateTimeOffset.UtcNow);
        if (decision == AnchorDecision.Wait)
        {
            return null;
        }

        if (decision == AnchorDecision.UseApi)
        {
            return _anchor.Latest;
        }

        if (_mainWindow == IntPtr.Zero)
        {
            return _anchor.Latest;
        }

        if (NativeMethods.IsIconic(_mainWindow))
        {
            return new AnchorSnapshot(false, 0, 0, 0, 0, isMinimized: true);
        }

        if (!NativeMethods.GetWindowRect(_mainWindow, out NativeMethods.Rect rect)
            || !OverlayPlacement.IsUsable(rect.Left, rect.Top, rect.Right, rect.Bottom))
        {
            return _anchor.Latest;
        }

        return new AnchorSnapshot(true, rect.Left, rect.Top, rect.Right, rect.Bottom, isMinimized: false, isMainWindow: true);
    }

    private static void Place(OverlayWindow window, AnchorSnapshot anchor, double extraTopPixels)
    {
        double scale = window.Scale;
        double top = anchor.Top + (anchor.IsMainWindow ? OverlayPlacement.RibbonHeightDip * scale : 0) + extraTopPixels;
        (double x, double y) = OverlayPlacement.TopRight(anchor.Left, top, anchor.Right, OverlayWidthDip * scale, OverlayPlacement.InsetDip * scale);
        window.MoveToPixels(x, y);
    }
}
