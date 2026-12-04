// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using BIMproxy.Core.Access;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Audit;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.Themes;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>
/// Shared MVVM ViewModel for both the compact dockable panel and the expanded BIMproxy window.
/// Batches activity feed updates to at most one UI pass per 100 ms, loads audit history off the UI thread,
/// persists UI preferences in <c>%LOCALAPPDATA%\BIMproxy\ui.json</c>, and keeps selection synchronized across modes.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "WPF data binding requires instance properties on the view model.")]
public sealed partial class PanelViewModel : INotifyPropertyChanged, IDisposable
{
    /// <summary>Maximum number of audit records loaded for the History view.</summary>
    public const int HistoryFetchLimit = 500;

    private static readonly TimeSpan ActivityBatchInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ClockTickInterval = TimeSpan.FromSeconds(1);

    private readonly IActivityFeed _activity;
    private readonly IAiAccessGate _accessGate;
    private readonly IAuditJournal _journal;
    private readonly BimproxyHostInfo _hostInfo;
    private readonly Dispatcher _dispatcher;
    private readonly ThemeManager? _themeManager;
    private readonly string _preferencesPath;
    private readonly ConcurrentQueue<ActivityEvent> _pendingEvents = new();
    private readonly RecentActivityList _recent = new();
    private readonly DispatcherTimer _batchTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _clockTimer;

    private IReadOnlyList<AuditRecord> _allHistoryRecords = Array.Empty<AuditRecord>();
    private UiPreferences _preferences;
    private ConnectionState _connectionState;
    private string? _lastClientName;
    private string _historySearchQuery = string.Empty;
    private HistoryListItem? _selectedHistoryItem;
    private string? _pendingSelectedCallId;
    private bool _isHistoryLoading;
    private bool _toastVisible;
    private string _toastMessage = string.Empty;
    private bool _isReducedMotion;
    private ILiveViewHighlighter? _liveViewHighlighter;
    private bool _disposed;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="activity">Live activity feed.</param>
    /// <param name="accessGate">Session AI access gate (default on, not persisted).</param>
    /// <param name="journal">Audit journal queried off the UI thread for History.</param>
    /// <param name="hostInfo">Host metadata (Revit/BIMproxy version, privacy level, audit mode, main HWND).</param>
    /// <param name="dispatcher">UI dispatcher (Revit main thread).</param>
    /// <param name="themeManager">Optional theme manager (provides reduced-motion notifications).</param>
    /// <param name="preferencesPath">Optional path to <c>ui.json</c>; defaults to <see cref="UiPreferences.DefaultPath"/>.</param>
    public PanelViewModel(
        IActivityFeed activity,
        IAiAccessGate accessGate,
        IAuditJournal journal,
        BimproxyHostInfo hostInfo,
        Dispatcher dispatcher,
        ThemeManager? themeManager = null,
        string? preferencesPath = null)
    {
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _accessGate = accessGate ?? throw new ArgumentNullException(nameof(accessGate));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _hostInfo = hostInfo ?? throw new ArgumentNullException(nameof(hostInfo));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _themeManager = themeManager;
        _preferencesPath = preferencesPath ?? UiPreferences.DefaultPath;
        _preferences = UiPreferences.Load(_preferencesPath);
        _connectionState = _activity.Connection;
        _isReducedMotion = _themeManager?.IsReducedMotion ?? false;

        _batchTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = ActivityBatchInterval };
        _batchTimer.Tick += (_, _) => UiDispatch.RunGuarded(FlushPendingActivity);

        _toastTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = ToastDuration };
        _toastTimer.Tick += (_, _) => UiDispatch.RunGuarded(HideToast);

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = ClockTickInterval };
        _clockTimer.Tick += (_, _) => UiDispatch.RunGuarded(RefreshElapsedAndTimes);
        _clockTimer.Start();

        ExpandCommand = new ViewModels.RelayCommand(() => ExpandRequested?.Invoke(this, _preferences.SelectedPage));
        ToggleExpandCommand = new ViewModels.RelayCommand(() => ToggleExpandRequested?.Invoke(this, EventArgs.Empty));
        SeeAllHistoryCommand = new ViewModels.RelayCommand(() => OpenPage(ExpandedPage.History));
        OpenCallInHistoryCommand = new ViewModels.RelayCommand(param => OpenCallInHistory(param as string));
        HighlightHistoryItemCommand = new ViewModels.RelayCommand(param => _ = HighlightHistoryItemAsync(param as ViewModels.HistoryListItem ?? _selectedHistoryItem));
        RefreshHistoryCommand = new ViewModels.RelayCommand(() => _ = RefreshHistoryAsync());
        SelectPageCommand = new ViewModels.RelayCommand(param =>
        {
            if (param is ExpandedPage page)
            {
                SelectedPage = page;
            }
            else if (param is string name && Enum.TryParse(name, ignoreCase: true, out ExpandedPage parsed))
            {
                SelectedPage = parsed;
            }
        });

        _activity.ActivityChanged += OnActivityChanged;
        _activity.ConnectionChanged += OnConnectionChanged;
        _accessGate.Changed += OnAccessGateChanged;
        if (_themeManager is not null)
        {
            _themeManager.ReducedMotionChanged += OnReducedMotionChanged;
        }

        _ = RefreshHistoryAsync();
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the user asks to open the expanded window on a given page.</summary>
    public event EventHandler<ExpandedPage>? ExpandRequested;

    /// <summary>Raised when the user presses Ctrl+E to toggle between compact and expanded modes.</summary>
    public event EventHandler? ToggleExpandRequested;

    /// <summary>Raised when the ribbon badge or tooltip state changes.</summary>
    public event EventHandler? RibbonStateChanged;

    /// <summary>Gets the command that opens the expanded window.</summary>
    public ICommand ExpandCommand { get; }

    /// <summary>Gets the command triggered by Ctrl+E to toggle compact/expanded mode.</summary>
    public ICommand ToggleExpandCommand { get; }


    /// <summary>Gets the command invoked when clicking "See all" under Recent.</summary>
    public ICommand SeeAllHistoryCommand { get; }

    /// <summary>Gets the command invoked when clicking or double-clicking an action row.</summary>
    public ICommand OpenCallInHistoryCommand { get; }

    /// <summary>Gets the command invoked when clicking a History entry to highlight its elements again in Revit.</summary>
    public ICommand HighlightHistoryItemCommand { get; }

    /// <summary>Gets the command that reloads the audit journal off the UI thread.</summary>
    public ICommand RefreshHistoryCommand { get; }

    /// <summary>Gets the command that selects a page in the expanded navigation rail.</summary>
    public ICommand SelectPageCommand { get; }

    /// <summary>Gets the persisted UI preferences snapshot.</summary>
    public UiPreferences Preferences => _preferences;

    /// <summary>Gets the host metadata.</summary>
    public BimproxyHostInfo HostInfo => _hostInfo;

    /// <summary>Gets the last 5 completed calls for the compact panel.</summary>
    public ObservableCollection<ViewModels.CompactActionItem> RecentItems { get; } = [];

    /// <summary>Gets the live activity feed items for the expanded Activity page.</summary>
    public ObservableCollection<ViewModels.ActivityFeedItem> ActivityItems { get; } = [];

    /// <summary>Gets the flattened, day-grouped virtualized history items for the History page.</summary>
    public ObservableCollection<ViewModels.HistoryListItem> HistoryItems { get; } = [];

    // --- Localized static labels (from Strings.resx) ---

    /// <summary>Gets the application name.</summary>
    public string AppName => UiStrings.Get("App_Name");

    /// <summary>Gets the AI access card title.</summary>
    public string AccessTitle => UiStrings.Get("Access_Title");

    /// <summary>Gets the AI access switch accessible name.</summary>
    public string AccessSwitchAutomation => UiStrings.Get("Access_SwitchAutomation");

    /// <summary>Gets the "NOW" section header.</summary>
    public string SectionNow => UiStrings.Get("Section_Now");

    /// <summary>Gets the "NEEDS YOU" section header.</summary>
    public string SectionNeedsYou => UiStrings.Get("Section_NeedsYou");

    /// <summary>Gets the "RECENT" section header.</summary>
    public string SectionRecent => UiStrings.Get("Section_Recent");

    /// <summary>Gets the "See all" link text.</summary>
    public string SeeAllLabel => UiStrings.Get("Compact_SeeAll");

    /// <summary>Gets the expand button tooltip.</summary>
    public string ExpandTooltip => UiStrings.Get("Compact_ExpandTooltip");

    /// <summary>Gets the expand button accessible name.</summary>
    public string ExpandAutomation => UiStrings.Get("Compact_ExpandAutomation");

    /// <summary>Gets the empty recent list text.</summary>
    public string NoRecentText => UiStrings.Get("Compact_NoRecent");

    /// <summary>Gets the Details button label.</summary>
    public string ApprovalDetailsLabel => UiStrings.Get("Approval_Details");

    /// <summary>Gets the Decline button label.</summary>
    public string ApprovalDeclineLabel => UiStrings.Get("Approval_Decline");

    /// <summary>Gets the Approve button label.</summary>
    public string ApprovalApproveLabel => UiStrings.Get("Approval_Approve");

    /// <summary>Gets the Activity nav label.</summary>
    public string NavActivity => UiStrings.Get("Nav_Activity");

    /// <summary>Gets the History nav label.</summary>
    public string NavHistory => UiStrings.Get("Nav_History");

    /// <summary>Gets the Approvals nav label.</summary>
    public string NavApprovals => UiStrings.Get("Nav_Approvals");

    /// <summary>Gets the Settings nav label.</summary>
    public string NavSettings => UiStrings.Get("Nav_Settings");

    /// <summary>Gets the Status nav label.</summary>
    public string NavStatus => UiStrings.Get("Nav_Status");

    /// <summary>Gets the Activity page title.</summary>
    public string ActivityTitle => UiStrings.Get("Activity_Title");

    /// <summary>Gets the Activity page subtitle.</summary>
    public string ActivitySubtitle => UiStrings.Get("Activity_Subtitle");

    /// <summary>Gets the Activity empty-state text.</summary>
    public string ActivityEmptyText => UiStrings.Get("Activity_Empty");

    /// <summary>Gets the History page title.</summary>
    public string HistoryTitle => UiStrings.Get("History_Title");

    /// <summary>Gets the History search placeholder.</summary>
    public string HistorySearchPlaceholder => UiStrings.Get("History_SearchPlaceholder");

    /// <summary>Gets the History search accessible name.</summary>
    public string HistorySearchAutomation => UiStrings.Get("History_SearchAutomation");

    /// <summary>Gets the History refresh button label.</summary>
    public string HistoryRefreshLabel => UiStrings.Get("History_Refresh");

    /// <summary>Gets the History empty-state text.</summary>
    public string HistoryEmptyText => UiStrings.Get("History_Empty");

    /// <summary>Gets the History detail empty prompt.</summary>
    public string HistorySelectPrompt => UiStrings.Get("History_SelectPrompt");

    /// <summary>Gets the "Request" tab header.</summary>
    public string HistoryTabRequest => UiStrings.Get("History_TabRequest");

    /// <summary>Gets the "Raw response" tab header.</summary>
    public string HistoryTabRawResponse => UiStrings.Get("History_TabRawResponse");

    /// <summary>Gets the History detail Tool metadata label.</summary>
    public string HistoryMetaTool => UiStrings.Get("History_MetaTool");

    /// <summary>Gets the History detail Client metadata label.</summary>
    public string HistoryMetaClient => UiStrings.Get("History_MetaClient");


    /// <summary>Gets the History detail Duration metadata label.</summary>
    public string HistoryMetaDuration => UiStrings.Get("History_MetaDuration");

    /// <summary>Gets the History detail Error code metadata label.</summary>
    public string HistoryMetaError => UiStrings.Get("History_MetaError");

    /// <summary>Gets the History detail Decision metadata label.</summary>
    public string HistoryMetaApproval => UiStrings.Get("History_MetaApproval");

    /// <summary>Gets the Approvals page title.</summary>
    public string ApprovalsTitle => UiStrings.Get("Approvals_Title");

    /// <summary>Gets the Approvals page subtitle.</summary>
    public string ApprovalsSubtitle => UiStrings.Get("Approvals_Subtitle");

    /// <summary>Gets the Approvals empty state title.</summary>
    public string ApprovalsEmptyTitle => UiStrings.Get("Approvals_EmptyTitle");

    /// <summary>Gets the Approvals empty state body.</summary>
    public string ApprovalsEmptyBody => UiStrings.Get("Approvals_EmptyBody");

    /// <summary>Gets the Settings page title.</summary>
    public string SettingsTitle => UiStrings.Get("Settings_Title");

    /// <summary>Gets the Settings Privacy section header.</summary>
    public string SettingsPrivacySection => UiStrings.Get("Settings_PrivacySection");

    /// <summary>Gets the Settings Privacy row label.</summary>
    public string SettingsPrivacyLabel => UiStrings.Get("Settings_PrivacyLabel");


    /// <summary>Gets the Settings Window section header.</summary>
    public string SettingsWindowSection => UiStrings.Get("Settings_WindowSection");

    /// <summary>Gets the Settings Notifications label.</summary>
    public string SettingsNotificationsLabel => UiStrings.Get("Settings_NotificationsLabel");

    /// <summary>Gets the Settings Notifications description.</summary>
    public string SettingsNotificationsDescription => UiStrings.Get("Settings_NotificationsDescription");




    /// <summary>Gets the Status page title.</summary>
    public string StatusTitle => UiStrings.Get("Status_Title");

    /// <summary>Gets the Status Connection section header.</summary>
    public string StatusConnectionSection => UiStrings.Get("Status_ConnectionSection");

    /// <summary>Gets the Status Session label.</summary>
    public string StatusConnectionLabel => UiStrings.Get("Status_ConnectionLabel");

    /// <summary>Gets the Status Client label.</summary>
    public string StatusClientLabel => UiStrings.Get("Status_ClientLabel");

    /// <summary>Gets the Status Environment section header.</summary>
    public string StatusEnvironmentSection => UiStrings.Get("Status_EnvironmentSection");

    /// <summary>Gets the Status Revit version label.</summary>
    public string StatusRevitVersionLabel => UiStrings.Get("Status_RevitVersionLabel");

    /// <summary>Gets the Status BIMproxy version label.</summary>
    public string StatusBimproxyVersionLabel => UiStrings.Get("Status_BimproxyVersionLabel");

    /// <summary>Gets the Status Audit mode label.</summary>
    public string StatusAuditModeLabel => UiStrings.Get("Status_AuditModeLabel");

    // --- Live state properties ---

    /// <summary>Gets or sets whether AI access is currently enabled (bound to the one-click switch).</summary>
    public bool IsAccessEnabled
    {
        get => _accessGate.IsEnabled;
        set
        {
            if (_accessGate.IsEnabled != value)
            {
                _accessGate.SetEnabled(value);
            }
        }
    }

    /// <summary>Gets the subtitle of the AI access card.</summary>
    public string AccessSubtitle
    {
        get
        {
            if (!_accessGate.IsEnabled)
            {
                return UiStrings.Get("Access_OffSubtitle");
            }

            if (IsWorkingVisible && HasCurrentAction)
            {
                string target = CurrentTargetLabel;
                string summary = string.IsNullOrEmpty(target) ? CurrentStateLabel : CurrentStateLabel + " · " + target;
                return CurrentHasProgress ? summary + " (" + CurrentProgressLabel + ")" : summary;
            }

            string client = _connectionState == ConnectionState.Ready
                ? ClientNameLabel
                : UiStrings.StateLabel(UiState.Disconnected);
            return client + " · Revit " + _hostInfo.RevitVersion;
        }
    }

    /// <summary>Gets the tone of the AI access status dot.</summary>
    public UiTone AccessStatusTone
    {
        get
        {
            // The dot tells whether the AI can work now: grey when off or disconnected, green when ready, blue while
            // working, amber when the user is needed. A past error stays in the Recent list, not on the dot.
            if (!_accessGate.IsEnabled || _connectionState != ConnectionState.Ready)
            {
                return UiTone.Neutral;
            }

            UiTone tone = StatePresentationMapper.Describe(HeadlineState).Tone;
            return tone == UiTone.Err ? UiTone.Ok : tone;
        }
    }

    /// <summary>Gets a value indicating whether Windows reduced motion is enabled.</summary>
    public bool IsReducedMotion
    {
        get => _isReducedMotion;
        private set
        {
            if (_isReducedMotion != value)
            {
                _isReducedMotion = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Gets a value indicating whether an AI call is currently executing.</summary>
    public bool HasCurrentAction => _recent.CurrentAction is not null;

    /// <summary>Gets the localized state label of the current action.</summary>
    public string CurrentStateLabel => _recent.CurrentAction is { } a
        ? UiStrings.StateLabel(a.UiState)
        : string.Empty;

    /// <summary>Gets the target / tool plain-language label of the current action.</summary>
    public string CurrentTargetLabel => _recent.CurrentAction is { } a
        ? UiStrings.ToolActiveLabel(a.Tool)
        : string.Empty;

    /// <summary>Gets the formatted elapsed time of the current action.</summary>
    public string CurrentElapsedLabel => _recent.CurrentAction is { } a
        ? HistoryPresenter.FormatDuration(DateTimeOffset.UtcNow - a.StartedAt, CultureInfo.CurrentCulture)
        : string.Empty;

    /// <summary>Gets the icon key of the current action.</summary>
    public string CurrentIconKey => _recent.CurrentAction is { } a
        ? StatePresentationMapper.Describe(a.UiState).IconKey
        : "Icon.Lines";

    /// <summary>Gets the semantic tone of the current action.</summary>
    public UiTone CurrentTone => _recent.CurrentAction is { } a
        ? StatePresentationMapper.Describe(a.UiState).Tone
        : UiTone.Accent;

    /// <summary>Gets a value indicating whether determinate progress is known for the current action.</summary>
    public bool CurrentHasProgress => _recent.CurrentAction is { ProgressCurrent: not null, ProgressTotal: > 0 };

    /// <summary>Gets the current progress count.</summary>
    public double CurrentProgressCurrent => _recent.CurrentAction?.ProgressCurrent ?? 0;

    /// <summary>Gets the total progress count.</summary>
    public double CurrentProgressTotal => _recent.CurrentAction?.ProgressTotal ?? 100;

    /// <summary>Gets the "n / total" progress label.</summary>
    public string CurrentProgressLabel => _recent.CurrentAction is { ProgressCurrent: { } c, ProgressTotal: { } t }
        ? string.Format(CultureInfo.CurrentCulture, "{0} / {1}", c, t)
        : string.Empty;

    /// <summary>Gets a value indicating whether the "Needs you" card is visible.</summary>
    public bool HasNeedsYou => HasPendingApproval || _recent.NeedsUserItem is not null;

    /// <summary>Gets the title of the "Needs you" card.</summary>
    public string NeedsYouTitle => HasPendingApproval
        ? PendingApprovalTitle
        : _recent.NeedsUserItem is not null
            ? UiStrings.Get("NeedsYou_CloseDialogTitle")
            : string.Empty;

    /// <summary>Gets the one-line summary of the "Needs you" card.</summary>
    public string NeedsYouSummary => HasPendingApproval
        ? PendingApprovalSummary
        : _recent.NeedsUserItem is { } item
            ? UiStrings.Get(StatePresentationMapper.GetWaitingActionKey(item.Cause) ?? StatePresentationMapper.CloseDialogActionKey)
            : string.Empty;

    /// <summary>Gets the secondary metadata line of the "Needs you" card (reversibility, risk, countdown).</summary>
    public string NeedsYouMeta => HasPendingApproval ? PendingApprovalMeta : string.Empty;

    /// <summary>Gets the code of the script waiting for approval (shown on demand in the card), or null.</summary>
    public string? NeedsYouCode => HasPendingApproval ? PendingApprovalCode : null;

    /// <summary>Gets a value indicating whether Approve/Refuse buttons are shown (true for approval mode, false for Revit dialogs).</summary>
    public bool NeedsYouHasDecisionButtons => HasPendingApproval;

    /// <summary>Gets the number of items waiting on the user.</summary>
    public int ApprovalsCount => (_approvalStateMachine?.PendingCount ?? 0) + (_recent.NeedsUserItem is not null ? 1 : 0);

    /// <summary>Gets a value indicating whether the Approvals nav badge count is visible.</summary>
    public bool HasApprovalsBadge => ApprovalsCount > 0;

    /// <summary>Gets a value indicating whether the compact Recent list has any items.</summary>
    public bool HasRecentItems => RecentItems.Count > 0;

    /// <summary>Gets a value indicating whether the expanded Activity feed has any items.</summary>
    public bool HasActivityItems => ActivityItems.Count > 0;

    /// <summary>Gets a value indicating whether the History list has any matching items.</summary>
    public bool HasHistoryItems => HistoryItems.Count > 0;

    /// <summary>Gets a value indicating whether History is currently loading off-thread.</summary>
    public bool IsHistoryLoading
    {
        get => _isHistoryLoading;
        private set
        {
            if (_isHistoryLoading != value)
            {
                _isHistoryLoading = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Gets or sets the History search query (filters on tool name and error code).</summary>
    public string HistorySearchQuery
    {
        get => _historySearchQuery;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_historySearchQuery, normalized, StringComparison.Ordinal))
            {
                _historySearchQuery = normalized;
                OnPropertyChanged();
                RebuildHistoryItems();
            }
        }
    }

    /// <summary>Gets or sets the selected History item shown in the detail pane.</summary>
    public ViewModels.HistoryListItem? SelectedHistoryItem
    {
        get => _selectedHistoryItem;
        set
        {
            if (value is { IsDayHeader: true })
            {
                return;
            }

            if (!ReferenceEquals(_selectedHistoryItem, value))
            {
                _selectedHistoryItem = value;
                _pendingSelectedCallId = value?.CallId;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSelectedHistoryItem));
                RefreshAiView();
                NotifyHistoryUndoState();
            }
        }
    }

    /// <summary>Gets a value indicating whether a History call is currently selected.</summary>
    public bool HasSelectedHistoryItem => _selectedHistoryItem is not null;

    /// <summary>Gets a value indicating whether the toast strip is currently visible.</summary>
    public bool ToastVisible
    {
        get => _toastVisible;
        private set
        {
            if (_toastVisible != value)
            {
                _toastVisible = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Gets the current toast message.</summary>
    public string ToastMessage
    {
        get => _toastMessage;
        private set
        {
            if (!string.Equals(_toastMessage, value, StringComparison.Ordinal))
            {
                _toastMessage = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Gets or sets the selected page in the expanded window.</summary>
    public ExpandedPage SelectedPage
    {
        get => _preferences.SelectedPage;
        set
        {
            if (_preferences.SelectedPage != value)
            {
                _preferences = _preferences with { SelectedPage = value };
                _preferences.TrySave(_preferencesPath);
                NotifyPageProperties();
                if (value == ExpandedPage.History)
                {
                    _ = RefreshHistoryAsync();
                }
            }
        }
    }

    /// <summary>Gets or sets whether the Activity page is selected.</summary>
    public bool IsActivityPage
    {
        get => SelectedPage == ExpandedPage.Activity;
        set
        {
            if (value)
            {
                SelectedPage = ExpandedPage.Activity;
            }
        }
    }

    /// <summary>Gets or sets whether the History page is selected.</summary>
    public bool IsHistoryPage
    {
        get => SelectedPage == ExpandedPage.History;
        set
        {
            if (value)
            {
                SelectedPage = ExpandedPage.History;
            }
        }
    }

    /// <summary>Gets or sets whether the Approvals page is selected.</summary>
    public bool IsApprovalsPage
    {
        get => SelectedPage == ExpandedPage.Approvals;
        set
        {
            if (value)
            {
                SelectedPage = ExpandedPage.Approvals;
            }
        }
    }

    /// <summary>Gets or sets whether the Settings page is selected.</summary>
    public bool IsSettingsPage
    {
        get => SelectedPage == ExpandedPage.Settings;
        set
        {
            if (value)
            {
                SelectedPage = ExpandedPage.Settings;
            }
        }
    }

    /// <summary>Gets or sets whether the Status page is selected.</summary>
    public bool IsStatusPage
    {
        get => SelectedPage == ExpandedPage.Status;
        set
        {
            if (value)
            {
                SelectedPage = ExpandedPage.Status;
            }
        }
    }

    /// <summary>Gets or sets whether brief toast notifications are enabled (persisted in <c>ui.json</c>).</summary>
    public bool NotificationsEnabled
    {
        get => _preferences.NotificationsEnabled;
        set
        {
            if (_preferences.NotificationsEnabled != value)
            {
                _preferences = _preferences with { NotificationsEnabled = value };
                _preferences.TrySave(_preferencesPath);
                OnPropertyChanged();
                if (!value)
                {
                    HideToast();
                }
            }
        }
    }

    // --- Status & Ribbon properties ---

    /// <summary>Gets the main headline UI state.</summary>
    public UiState HeadlineState => StatePresentationMapper.ResolveHeadlineState(
        _connectionState,
        _recent.CurrentAction?.UiState,
        HasNeedsYou,
        _recent.HasUnreadError);

    /// <summary>Gets the localized headline state label.</summary>
    public string HeadlineStateLabel => UiStrings.StateLabel(HeadlineState);

    /// <summary>Gets the icon key of the headline state.</summary>
    public string HeadlineIconKey => StatePresentationMapper.Describe(HeadlineState).IconKey;

    /// <summary>Gets the semantic tone of the headline state.</summary>
    public UiTone HeadlineTone => StatePresentationMapper.Describe(HeadlineState).Tone;

    /// <summary>Gets the localized connection state label.</summary>
    public string ConnectionStateLabel => UiStrings.StateLabel(StatePresentationMapper.FromConnectionState(_connectionState));

    /// <summary>Gets the connection icon key.</summary>
    public string ConnectionIconKey => StatePresentationMapper.Describe(StatePresentationMapper.FromConnectionState(_connectionState)).IconKey;

    /// <summary>Gets the connection semantic tone.</summary>
    public UiTone ConnectionTone => StatePresentationMapper.Describe(StatePresentationMapper.FromConnectionState(_connectionState)).Tone;

    /// <summary>Gets the connected client display name.</summary>
    public string ClientNameLabel
    {
        get
        {
            if (_connectionState != ConnectionState.Ready)
            {
                return UiStrings.Get("Access_NoClient");
            }

            return ClientDisplayName.From(_lastClientName, UiStrings.Get("Access_DefaultClient"));
        }
    }

    /// <summary>Gets the Revit version string.</summary>
    public string RevitVersion => _hostInfo.RevitVersion;

    /// <summary>Gets the BIMproxy add-in version string.</summary>
    public string BimproxyVersion => _hostInfo.BimproxyVersion;

    /// <summary>Gets the localized audit journal mode description.</summary>
    public string AuditJournalMode => _hostInfo.IsPersistentAuditJournal
        ? UiStrings.Get("Status_AuditSqlite")
        : UiStrings.Get("Status_AuditInMemory");

    /// <summary>Gets the current ribbon button badge kind.</summary>
    public RibbonBadgeKind RibbonBadgeKind => StatePresentationMapper.ResolveRibbonBadge(
        _connectionState,
        _recent.CurrentAction?.UiState,
        HasNeedsYou,
        _recent.HasUnreadError);

    /// <summary>Gets the ribbon tooltip (state label).</summary>
    public string RibbonTooltip => "BIMproxy · " + HeadlineStateLabel + RibbonUpdateLine;

    /// <summary>Acknowledges unread errors when the user opens or focuses the BIMproxy window.</summary>
    public void AcknowledgeErrors()
    {
        if (_recent.HasUnreadError)
        {
            _recent.AcknowledgeErrors();
            NotifyHeadlineAndRibbon();
        }
    }

    /// <summary>Persists expanded window bounds and mode to <c>ui.json</c>.</summary>
    /// <param name="left">Window left coordinate.</param>
    /// <param name="top">Window top coordinate.</param>
    /// <param name="width">Window width.</param>
    /// <param name="height">Window height.</param>
    /// <param name="isExpanded">Whether the expanded window is open.</param>
    public void SaveWindowGeometry(double? left, double? top, double width, double height, bool isExpanded)
    {
        _preferences = _preferences with
        {
            WindowLeft = left,
            WindowTop = top,
            WindowWidth = Math.Max(UiPreferences.MinWindowWidth, width),
            WindowHeight = Math.Max(UiPreferences.MinWindowHeight, height),
            IsExpanded = isExpanded,
        };
        _preferences.TrySave(_preferencesPath);
    }

    /// <summary>Loads recent records from <see cref="IAuditJournal"/> off the UI thread and updates History.</summary>
    /// <returns>A task that completes once the UI list has been updated.</returns>
    public async Task RefreshHistoryAsync()
    {
        if (_disposed)
        {
            return;
        }

        IsHistoryLoading = true;
        try
        {
            IReadOnlyList<AuditRecord> records = await Task.Run(() => _journal.GetRecent(HistoryFetchLimit)).ConfigureAwait(false);
            await _dispatcher.InvokeAsyncSafe(() => ApplyHistoryRecords(records)).ConfigureAwait(true);
        }
        finally
        {
            await _dispatcher.InvokeAsyncSafe(() => IsHistoryLoading = false).ConfigureAwait(true);
        }
    }

    /// <summary>Flushes queued activity events and refreshes history synchronously (used by Debug off-screen capture).</summary>
    internal void PrepareForCapture()
    {
        FlushPendingActivity();
        IReadOnlyList<AuditRecord> records = _journal.GetRecent(HistoryFetchLimit);
        ApplyHistoryRecords(records);
        RefreshAiViewNow();
    }

    /// <summary>Attaches the live-view highlighter so clicking a History entry highlights its elements in Revit.</summary>
    /// <param name="highlighter">Live-view highlighter implementation.</param>
    public void AttachLiveView(ILiveViewHighlighter highlighter) =>
        _liveViewHighlighter = highlighter ?? throw new ArgumentNullException(nameof(highlighter));

    /// <summary>Highlights the elements of a clicked History item in Revit's active view (no-op if disabled or none recorded).</summary>
    /// <param name="item">The clicked history item.</param>
    /// <returns>The number of elements highlighted in Revit.</returns>
    public Task<int> HighlightHistoryItemAsync(ViewModels.HistoryListItem? item)
    {
        if (_disposed || _liveViewHighlighter is null || item is null || item.IsDayHeader || item.Record is null)
        {
            return Task.FromResult(0);
        }

        AuditEntry entry = item.Record.Entry;
        IReadOnlyList<string> uniqueIds = LiveViewSelector.SelectForHistory(entry);
        if (uniqueIds.Count == 0)
        {
            return Task.FromResult(0);
        }

        return _liveViewHighlighter.HighlightHistoryAsync(entry.DocumentId, uniqueIds, CancellationToken.None);
    }

    /// <summary>Selects a History call by id and highlights its recorded elements in Revit's active view.</summary>
    /// <param name="callId">Audit call id.</param>
    /// <returns>The number of elements highlighted in Revit.</returns>
    public Task<int> HighlightHistoryCallAsync(string callId)
    {
        if (_disposed || _liveViewHighlighter is null || string.IsNullOrWhiteSpace(callId))
        {
            return Task.FromResult(0);
        }

        AuditRecord? record = FindHistoryRecord(callId);
        if (record is null)
        {
            IReadOnlyList<AuditRecord> recent = _journal.GetRecent(HistoryFetchLimit);
            for (int i = 0; i < recent.Count; i++)
            {
                if (string.Equals(recent[i].Entry.CallId, callId, StringComparison.Ordinal))
                {
                    record = recent[i];
                    break;
                }
            }
        }

        if (record is null)
        {
            return Task.FromResult(0);
        }

        IReadOnlyList<string> uniqueIds = LiveViewSelector.SelectForHistory(record.Entry);
        if (uniqueIds.Count == 0)
        {
            return Task.FromResult(0);
        }

        return _liveViewHighlighter.HighlightHistoryAsync(record.Entry.DocumentId, uniqueIds, CancellationToken.None);
    }

    private AuditRecord? FindHistoryRecord(string callId)
    {
        for (int i = 0; i < _allHistoryRecords.Count; i++)
        {
            if (string.Equals(_allHistoryRecords[i].Entry.CallId, callId, StringComparison.Ordinal))
            {
                return _allHistoryRecords[i];
            }
        }

        return null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _activity.ActivityChanged -= OnActivityChanged;
        _activity.ConnectionChanged -= OnConnectionChanged;
        _accessGate.Changed -= OnAccessGateChanged;
        if (_themeManager is not null)
        {
            _themeManager.ReducedMotionChanged -= OnReducedMotionChanged;
        }

        _batchTimer.Stop();
        _toastTimer.Stop();
        _clockTimer.Stop();
        StopWorkingTimers();
        DisposeSettings();
        DisposeUndo();
        DisposeCircuitBreaker();
        DisposeApprovals();
        DisposeReveal();
        if (_updates is not null)
        {
            _updates.Changed -= OnUpdatesChanged;
        }
    }

    private void OpenPage(ExpandedPage page)
    {
        SelectedPage = page;
        ExpandRequested?.Invoke(this, page);
    }

    private void OpenCallInHistory(string? callId)
    {
        if (!string.IsNullOrEmpty(callId))
        {
            _pendingSelectedCallId = callId;
            TrySelectPendingCall();
            _ = HighlightHistoryCallAsync(callId!);
        }

        OpenPage(ExpandedPage.History);
    }

    private void OnActivityChanged(object? sender, ActivityEvent e)
    {
        _pendingEvents.Enqueue(e);
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (!_disposed && !_batchTimer.IsEnabled)
            {
                _batchTimer.Start();
            }
        });
    }

    private void OnConnectionChanged(object? sender, ConnectionState state) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            // A client that reconnects within a few seconds (server restart, test runner) is not a disconnection for
            // the user: the panel changes only after DisconnectGrace without a connection, and says nothing otherwise.
            _disconnectTimer ??= CreateTimer(DisconnectGrace, () => ApplyConnection(ConnectionState.Disconnected));
            if (state == ConnectionState.Disconnected)
            {
                if (_connectionState == ConnectionState.Ready && !_disconnectTimer.IsEnabled)
                {
                    _disconnectTimer.Start();
                }

                return;
            }

            _disconnectTimer.Stop();
            ApplyConnection(state);
        });

    private void ApplyConnection(ConnectionState state)
    {
        if (_disposed || _connectionState == state)
        {
            return;
        }

        _connectionState = state;
        OnPropertyChanged(nameof(ConnectionStateLabel));
        OnPropertyChanged(nameof(ConnectionIconKey));
        OnPropertyChanged(nameof(ConnectionTone));
        OnPropertyChanged(nameof(ClientNameLabel));
        OnPropertyChanged(nameof(AccessSubtitle));
        OnPropertyChanged(nameof(AccessStatusTone));
        NotifyHeadlineAndRibbon();
        NotifyMenuState();

        // No toast: the connection lives in the ribbon dot and the menu header only.
        if (state == ConnectionState.Ready)
        {
            _ = RefreshHistoryAsync();
        }
    }

    private void OnAccessGateChanged(object? sender, bool enabled) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            OnPropertyChanged(nameof(IsAccessEnabled));
            OnPropertyChanged(nameof(AccessSubtitle));
            OnPropertyChanged(nameof(AccessStatusTone));
            NotifyMenuState();
            if (!enabled)
            {
                ShowToast(UiStrings.Get("Toast_AccessOff"));
            }
        });

    private void OnReducedMotionChanged(object? sender, bool reduced) => IsReducedMotion = reduced;

    private void FlushPendingActivity()
    {
        _batchTimer.Stop();
        if (_disposed)
        {
            return;
        }

        bool anyChanged = false;
        bool anyFinished = false;
        while (_pendingEvents.TryDequeue(out ActivityEvent? ev))
        {
            if (!ClientDisplayName.IsHiddenActivity(ev) && !string.IsNullOrWhiteSpace(ev.ClientName)
                && !string.Equals(_lastClientName, ev.ClientName, StringComparison.Ordinal))
            {
                _lastClientName = ev.ClientName;
                OnPropertyChanged(nameof(ClientNameLabel));
                OnPropertyChanged(nameof(AccessSubtitle));
                NotifyMenuState();
            }

            if (_recent.Apply(ev))
            {
                anyChanged = true;
                if (!StatePresentationMapper.IsInProgress(ev.State))
                {
                    anyFinished = true;
                }
            }
        }

        if (!anyChanged)
        {
            return;
        }

        RebuildActivityLists();
        NotifyCurrentAndNeedsYou();
        NotifyHeadlineAndRibbon();

        if (anyFinished)
        {
            _ = RefreshHistoryAsync();
        }
    }

    private void RebuildActivityLists()
    {
        DateTimeOffset now = DateTimeOffset.Now;

        IReadOnlyList<ActivityItem> compact = _recent.GetCompactRecent(RecentActivityList.DefaultCompactLimit);
        RecentItems.Clear();
        for (int i = 0; i < compact.Count; i++)
        {
            ActivityItem item = compact[i];
            StatePresentation presentation = DescribeItem(item);
            string primary = UiStrings.ToolPastLabel(item.Tool);
            // One clean line per action: the label and the time. A second line only for an error, in plain words.
            string secondary = !string.IsNullOrEmpty(item.ErrorCode)
                ? ErrorText(item.ErrorCode!)
                : item.IsActive ? UiStrings.StateLabel(item.UiState) : string.Empty;
            string time = item.UpdatedAt.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
            string accessible = string.IsNullOrEmpty(secondary) ? primary + ", " + time : primary + ", " + secondary + ", " + time;
            RecentItems.Add(new ViewModels.CompactActionItem(
                item.CallId,
                item.Tool,
                primary,
                secondary,
                time,
                presentation.IconKey,
                presentation.Tone,
                accessible));
        }

        OnPropertyChanged(nameof(HasRecentItems));

        ActivityItems.Clear();
        for (int i = 0; i < _recent.Items.Count; i++)
        {
            ActivityItem item = _recent.Items[i];
            StatePresentation presentation = DescribeItem(item);
            string plain = item.IsActive ? UiStrings.ToolActiveLabel(item.Tool) : UiStrings.ToolPastLabel(item.Tool);
            string duration = item.Duration is { } d
                ? HistoryPresenter.FormatDuration(d, CultureInfo.CurrentCulture)
                : string.Empty;
            string stateLabel = item.UiState == UiState.Completed && !string.IsNullOrEmpty(duration)
                ? UiStrings.StateLabel(item.UiState) + " · " + duration
                : item.ErrorKind is ErrorKind.AiAdjusted ? UiStrings.Get("State_AiAdjusted") : UiStrings.StateLabel(item.UiState);
            string time = item.StartedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            ActivityItems.Add(new ViewModels.ActivityFeedItem(
                item.CallId,
                item.Tool,
                plain,
                stateLabel,
                presentation.IconKey,
                presentation.Tone,
                time,
                duration,
                item.ErrorCode));
        }

        OnPropertyChanged(nameof(HasActivityItems));
    }

    private void ApplyHistoryRecords(IReadOnlyList<AuditRecord> records)
    {
        if (_disposed)
        {
            return;
        }

        // Calls of test clients and internal checks stay in the journal but are never listed.
        var listed = new List<AuditRecord>(records.Count);
        for (int i = 0; i < records.Count; i++)
        {
            if (HistoryPresenter.IsListedForUser(records[i].Entry))
            {
                listed.Add(records[i]);
            }
        }

        records = listed;
        _allHistoryRecords = records;
        for (int i = 0; i < records.Count; i++)
        {
            string? client = records[i].Entry.ClientName;
            if (!string.IsNullOrWhiteSpace(client))
            {
                if (!string.Equals(_lastClientName, client, StringComparison.Ordinal))
                {
                    _lastClientName = client;
                    OnPropertyChanged(nameof(ClientNameLabel));
                    OnPropertyChanged(nameof(AccessSubtitle));
                    NotifyMenuState();
                }

                break;
            }
        }

        RebuildHistoryItems();
    }

    private void RebuildHistoryItems()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        IReadOnlyList<AuditRecord> filtered = HistoryPresenter.Filter(_allHistoryRecords, _historySearchQuery);
        IReadOnlyList<HistoryDayGroup> groups = HistoryPresenter.GroupByDay(filtered, now);

        string? previousCallId = _pendingSelectedCallId ?? _selectedHistoryItem?.CallId;
        HistoryItems.Clear();
        ViewModels.HistoryListItem? toSelect = null;
        ViewModels.HistoryListItem? firstCall = null;

        for (int g = 0; g < groups.Count; g++)
        {
            HistoryDayGroup group = groups[g];
            HistoryItems.Add(ViewModels.HistoryListItem.DayHeader(UiStrings.FormatDayGroup(group)));
            for (int r = 0; r < group.Records.Count; r++)
            {
                AuditRecord record = group.Records[r];
                ViewModels.HistoryListItem item = ViewModels.HistoryListItem.FromRecord(
                    record,
                    now,
                    isUndone: IsHistoryCallUndone(record.Entry.CallId));
                HistoryItems.Add(item);
                firstCall ??= item;
                if (previousCallId is not null && string.Equals(item.CallId, previousCallId, StringComparison.Ordinal))
                {
                    toSelect = item;
                }
            }
        }

        OnPropertyChanged(nameof(HasHistoryItems));
        SelectedHistoryItem = toSelect ?? firstCall;
    }

    private void TrySelectPendingCall()
    {
        if (string.IsNullOrEmpty(_pendingSelectedCallId))
        {
            return;
        }

        for (int i = 0; i < HistoryItems.Count; i++)
        {
            if (!HistoryItems[i].IsDayHeader && string.Equals(HistoryItems[i].CallId, _pendingSelectedCallId, StringComparison.Ordinal))
            {
                SelectedHistoryItem = HistoryItems[i];
                return;
            }
        }
    }

    private void RefreshElapsedAndTimes()
    {
        if (_disposed)
        {
            return;
        }

        if (HasCurrentAction)
        {
            OnPropertyChanged(nameof(CurrentElapsedLabel));
        }

        if (_recent.Items.Count > 0)
        {
            RebuildActivityLists();
        }

        RefreshCircuitBreakerCountdown();
        RefreshApprovalCountdown();
    }

    private void ShowToast(string message)
    {
        if (!_preferences.NotificationsEnabled || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        ToastMessage = message;
        ToastVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        ToastVisible = false;
    }

    private void NotifyCurrentAndNeedsYou()
    {
        OnPropertyChanged(nameof(HasCurrentAction));
        OnPropertyChanged(nameof(CurrentStateLabel));
        OnPropertyChanged(nameof(CurrentTargetLabel));
        OnPropertyChanged(nameof(CurrentElapsedLabel));
        OnPropertyChanged(nameof(CurrentIconKey));
        OnPropertyChanged(nameof(CurrentTone));
        OnPropertyChanged(nameof(CurrentHasProgress));
        OnPropertyChanged(nameof(CurrentProgressCurrent));
        OnPropertyChanged(nameof(CurrentProgressTotal));
        OnPropertyChanged(nameof(CurrentProgressLabel));
        OnPropertyChanged(nameof(HasNeedsYou));
        OnPropertyChanged(nameof(NeedsYouTitle));
        OnPropertyChanged(nameof(NeedsYouSummary));
        OnPropertyChanged(nameof(NeedsYouMeta));
        OnPropertyChanged(nameof(NeedsYouCode));
        OnPropertyChanged(nameof(NeedsYouHasDecisionButtons));
        OnPropertyChanged(nameof(ApprovalsCount));
        OnPropertyChanged(nameof(HasApprovalsBadge));
        UpdateWorkingIndicator();
    }

    private void NotifyHeadlineAndRibbon()
    {
        OnPropertyChanged(nameof(HeadlineState));
        OnPropertyChanged(nameof(HeadlineStateLabel));
        OnPropertyChanged(nameof(HeadlineIconKey));
        OnPropertyChanged(nameof(HeadlineTone));
        OnPropertyChanged(nameof(AccessStatusTone));
        OnPropertyChanged(nameof(RibbonBadgeKind));
        OnPropertyChanged(nameof(RibbonTooltip));
        RibbonStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyPageProperties()
    {
        OnPropertyChanged(nameof(SelectedPage));
        OnPropertyChanged(nameof(IsActivityPage));
        OnPropertyChanged(nameof(IsHistoryPage));
        OnPropertyChanged(nameof(IsApprovalsPage));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsStatusPage));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
