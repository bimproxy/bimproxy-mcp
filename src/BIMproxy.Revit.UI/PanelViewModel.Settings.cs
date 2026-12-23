// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.UI.Resources;

namespace BIMproxy.Revit.UI;

public sealed partial class PanelViewModel
{
    private BimproxySettingsStore? _settingsStore;
    private string _maxDeleteThresholdText = WriteThresholds.DefaultMaxDeleteWithoutConfirm.ToString(CultureInfo.InvariantCulture);
    private string _maxModifyThresholdText = WriteThresholds.DefaultMaxModifyWithoutConfirm.ToString(CultureInfo.InvariantCulture);
    private string? _thresholdsValidationError;
    private string _circuitMaxIdenticalText = CircuitBreakerSettings.DefaultMaxIdenticalCallsInWindow.ToString(CultureInfo.InvariantCulture);
    private string _circuitMaxFailuresText = CircuitBreakerSettings.DefaultMaxConsecutiveFailures.ToString(CultureInfo.InvariantCulture);
    private string _circuitMaxCallsPerMinuteText = CircuitBreakerSettings.DefaultMaxCallsPerMinute.ToString(CultureInfo.InvariantCulture);
    private string? _circuitBreakerValidationError;
    private bool _liveViewEnabled = true;
    private bool _centralActionsEnabled;
    private bool _approvalModeEnabled;
    private bool _approvalModeWrite = true;
    private bool _approvalModeDestructive = true;
    private bool _approvalModeScript = true;
    private ApprovalDestructiveScope _approvalDestructiveScope = ApprovalDestructiveScope.NeedsHuman;

    /// <summary>Gets the Settings Approval Mode section header.</summary>
    public string SettingsApprovalSection => UiStrings.Get("Settings_ApprovalSection");

    /// <summary>Gets the line under the approval group: off by default, and what happens without a card.</summary>
    public string SettingsApprovalFooter => _approvalModeEnabled && _approvalModeDestructive
        ? string.Empty
        : UiStrings.Format(
            "Settings_ApprovalFooter",
            ThresholdsInForce.MaxDeleteWithoutConfirm.ToString(CultureInfo.CurrentCulture),
            ThresholdsInForce.MaxModifyWithoutConfirm.ToString(CultureInfo.CurrentCulture));

    /// <summary>Gets the Settings Approval Mode master toggle label.</summary>
    public string SettingsApprovalEnabledLabel => UiStrings.Get("Settings_ApprovalEnabledLabel");

    /// <summary>Gets the Settings Approval Mode master toggle description.</summary>
    public string SettingsApprovalEnabledDescription => UiStrings.Get("Settings_ApprovalEnabledDescription");

    /// <summary>Gets the Settings Approval Mode Write level label.</summary>
    public string SettingsApprovalWriteLabel => UiStrings.Get("Settings_ApprovalWriteLabel");

    /// <summary>Gets the Settings Approval Mode Write level description.</summary>
    public string SettingsApprovalWriteDescription => UiStrings.Get("Settings_ApprovalWriteDescription");

    /// <summary>Gets the Settings Approval Mode Destructive level label.</summary>
    public string SettingsApprovalDestructiveLabel => UiStrings.Get("Settings_ApprovalDestructiveLabel");

    /// <summary>Gets the Settings Approval Mode Destructive level description.</summary>
    public string SettingsApprovalDestructiveDescription => UiStrings.Get("Settings_ApprovalDestructiveDescription");

    /// <summary>Gets the label of the row that chooses when a deletion or large change goes to the Revit card.</summary>
    public string SettingsApprovalScopeLabel => UiStrings.Get("Settings_ApprovalScopeLabel");

    private WriteThresholds ThresholdsInForce => (_settingsStore?.Current ?? BimproxySettings.Default).EffectiveThresholds;

    /// <summary>Gets the second choice of the scope: every deletion and large change.</summary>
    public string SettingsApprovalScopeAll => UiStrings.Get("Settings_ApprovalScopeAll");

    /// <summary>Gets or sets the scope of the deletion card as a list index: 0 = only when needed, 1 = always.</summary>
    public int ApprovalDestructiveScopeIndex
    {
        get => _approvalDestructiveScope == ApprovalDestructiveScope.All ? 1 : 0;
        set
        {
            ApprovalDestructiveScope scope = value == 1 ? ApprovalDestructiveScope.All : ApprovalDestructiveScope.NeedsHuman;
            if (value >= 0 && _approvalDestructiveScope != scope)
            {
                _approvalDestructiveScope = scope;
                NotifyApprovalScopeChanged();
                PersistApprovalMode();
            }
        }
    }

    /// <summary>Gets the Settings Approval Mode Script level label.</summary>
    public string SettingsApprovalScriptLabel => UiStrings.Get("Settings_ApprovalScriptLabel");

    /// <summary>Gets the Settings Approval Mode Script level description.</summary>
    public string SettingsApprovalScriptDescription => UiStrings.Get("Settings_ApprovalScriptDescription");

    /// <summary>Gets or sets whether optional "Approve in Revit" mode is enabled (on for a new install).</summary>
    public bool ApprovalModeEnabled
    {
        get => _approvalModeEnabled;
        set
        {
            if (_approvalModeEnabled != value)
            {
                _approvalModeEnabled = value;
                OnPropertyChanged();
                NotifyDeleteLimitUse();
                NotifyProtection();
                PersistApprovalMode();
            }
        }
    }

    /// <summary>Gets or sets whether Write operations require approval in Revit when approval mode is enabled.</summary>
    public bool ApprovalModeWrite
    {
        get => _approvalModeWrite;
        set
        {
            if (_approvalModeWrite != value)
            {
                _approvalModeWrite = value;
                OnPropertyChanged();
                PersistApprovalMode();
            }
        }
    }

    /// <summary>Gets or sets whether Destructive operations require approval in Revit when approval mode is enabled.</summary>
    public bool ApprovalModeDestructive
    {
        get => _approvalModeDestructive;
        set
        {
            if (_approvalModeDestructive != value)
            {
                _approvalModeDestructive = value;
                OnPropertyChanged();
                NotifyDeleteLimitUse();
                PersistApprovalMode();
            }
        }
    }

    /// <summary>Gets or sets whether Script operations require approval in Revit when approval mode is enabled.</summary>
    public bool ApprovalModeScript
    {
        get => _approvalModeScript;
        set
        {
            if (_approvalModeScript != value)
            {
                _approvalModeScript = value;
                OnPropertyChanged();
                PersistApprovalMode();
            }
        }
    }

    /// <summary>Gets the Settings Live View switch label ("Show the AI's actions in the view").</summary>
    public string SettingsLiveViewLabel => UiStrings.Get("Settings_LiveViewLabel");

    /// <summary>Gets the Settings Live View switch description.</summary>
    public string SettingsLiveViewDescription => UiStrings.Get("Settings_LiveViewDescription");

    /// <summary>Gets or sets whether AI actions are temporarily highlighted in the active Revit view.</summary>
    public bool LiveViewEnabled
    {
        get => _liveViewEnabled;
        set
        {
            if (_liveViewEnabled != value)
            {
                _liveViewEnabled = value;
                OnPropertyChanged();
                _ = _settingsStore?.UpdateLiveViewEnabled(value);
            }
        }
    }

    /// <summary>Gets the title of the group of the central model actions.</summary>
    public string SettingsWorksharingSection => UiStrings.Get("Settings_WorksharingSection");

    /// <summary>Gets the label of the central model actions switch.</summary>
    public string SettingsCentralActionsLabel => UiStrings.Get("Settings_CentralActionsLabel");

    /// <summary>Gets the description of the central model actions switch.</summary>
    public string SettingsCentralActionsDescription => UiStrings.Get("Settings_CentralActionsDescription");

    /// <summary>Gets or sets whether the AI may relinquish and synchronize with the central model (each synchronization still needs approval).</summary>
    public bool CentralActionsEnabled
    {
        get => _centralActionsEnabled;
        set
        {
            if (_centralActionsEnabled != value)
            {
                _centralActionsEnabled = value;
                OnPropertyChanged();
                _ = _settingsStore?.UpdateCentralActionsEnabled(value);
            }
        }
    }

    /// <summary>Gets the Max Delete threshold label.</summary>
    public string SettingsMaxDeleteLabel => UiStrings.Get("Settings_MaxDeleteLabel");

    /// <summary>Gets the Max Delete threshold description.</summary>
    public string SettingsMaxDeleteDescription => UiStrings.Get("Settings_MaxDeleteDescription");

    /// <summary>Gets the Max Modify threshold label.</summary>
    public string SettingsMaxModifyLabel => UiStrings.Get("Settings_MaxModifyLabel");

    /// <summary>Gets the Max Modify threshold description.</summary>
    public string SettingsMaxModifyDescription => UiStrings.Get("Settings_MaxModifyDescription");

    /// <summary>Gets the Settings Circuit Breaker section header.</summary>
    public string SettingsCircuitBreakerSection => UiStrings.Get("Settings_CircuitBreakerSection");

    /// <summary>Gets the identical calls threshold label.</summary>
    public string SettingsCircuitIdenticalLabel => UiStrings.Get("Settings_CircuitIdenticalLabel");

    /// <summary>Gets the identical calls threshold description.</summary>
    public string SettingsCircuitIdenticalDescription => UiStrings.Get("Settings_CircuitIdenticalDescription");

    /// <summary>Gets the consecutive failures threshold label.</summary>
    public string SettingsCircuitFailuresLabel => UiStrings.Get("Settings_CircuitFailuresLabel");

    /// <summary>Gets the consecutive failures threshold description.</summary>
    public string SettingsCircuitFailuresDescription => UiStrings.Get("Settings_CircuitFailuresDescription");

    /// <summary>Gets the calls per minute threshold label.</summary>
    public string SettingsCircuitRateLabel => UiStrings.Get("Settings_CircuitRateLabel");

    /// <summary>Gets the calls per minute threshold description.</summary>
    public string SettingsCircuitRateDescription => UiStrings.Get("Settings_CircuitRateDescription");

    /// <summary>Gets or sets the text input for the delete confirmation threshold (positive integer).</summary>
    public string MaxDeleteThresholdText
    {
        get => _maxDeleteThresholdText;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_maxDeleteThresholdText, normalized, StringComparison.Ordinal))
            {
                _maxDeleteThresholdText = normalized;
                OnPropertyChanged();
                TryApplyThresholds();
            }
        }
    }

    /// <summary>Gets or sets the text input for the modify confirmation threshold (positive integer).</summary>
    public string MaxModifyThresholdText
    {
        get => _maxModifyThresholdText;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_maxModifyThresholdText, normalized, StringComparison.Ordinal))
            {
                _maxModifyThresholdText = normalized;
                OnPropertyChanged();
                TryApplyThresholds();
            }
        }
    }

    /// <summary>Gets the inline validation error for threshold inputs, or null when valid.</summary>
    public string? ThresholdsValidationError
    {
        get => _thresholdsValidationError;
        private set
        {
            if (!string.Equals(_thresholdsValidationError, value, StringComparison.Ordinal))
            {
                _thresholdsValidationError = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasThresholdsValidationError));
            }
        }
    }

    /// <summary>Gets a value indicating whether a threshold validation error is currently displayed.</summary>
    public bool HasThresholdsValidationError => !string.IsNullOrEmpty(_thresholdsValidationError);

    /// <summary>Gets or sets the text input for the identical calls limit within 60 s (&gt;= 2).</summary>
    public string CircuitMaxIdenticalText
    {
        get => _circuitMaxIdenticalText;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_circuitMaxIdenticalText, normalized, StringComparison.Ordinal))
            {
                _circuitMaxIdenticalText = normalized;
                OnPropertyChanged();
                TryApplyCircuitBreakerSettings();
            }
        }
    }

    /// <summary>Gets or sets the text input for the consecutive failures limit per tool (&gt;= 1).</summary>
    public string CircuitMaxFailuresText
    {
        get => _circuitMaxFailuresText;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_circuitMaxFailuresText, normalized, StringComparison.Ordinal))
            {
                _circuitMaxFailuresText = normalized;
                OnPropertyChanged();
                TryApplyCircuitBreakerSettings();
            }
        }
    }

    /// <summary>Gets or sets the text input for the maximum calls per minute limit (&gt;= 1).</summary>
    public string CircuitMaxCallsPerMinuteText
    {
        get => _circuitMaxCallsPerMinuteText;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_circuitMaxCallsPerMinuteText, normalized, StringComparison.Ordinal))
            {
                _circuitMaxCallsPerMinuteText = normalized;
                OnPropertyChanged();
                TryApplyCircuitBreakerSettings();
            }
        }
    }

    /// <summary>Gets the inline validation error for circuit breaker inputs, or null when valid.</summary>
    public string? CircuitBreakerValidationError
    {
        get => _circuitBreakerValidationError;
        private set
        {
            if (!string.Equals(_circuitBreakerValidationError, value, StringComparison.Ordinal))
            {
                _circuitBreakerValidationError = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCircuitBreakerValidationError));
            }
        }
    }

    /// <summary>Gets a value indicating whether a circuit breaker validation error is currently displayed.</summary>
    public bool HasCircuitBreakerValidationError => !string.IsNullOrEmpty(_circuitBreakerValidationError);

    /// <summary>
    /// Attaches the live <see cref="BimproxySettingsStore"/> so Settings edits persist and take effect immediately.
    /// </summary>
    public void AttachSettings(BimproxySettingsStore store)
    {
        if (_settingsStore is not null)
        {
            _settingsStore.Changed -= OnSettingsStoreChanged;
            _settingsStore.ExpertSigningFailed -= OnExpertSigningFailed;
        }

        _settingsStore = store ?? throw new ArgumentNullException(nameof(store));
        _privacyChoice = null;
        _settingsStore.Changed += OnSettingsStoreChanged;
        _settingsStore.ExpertSigningFailed += OnExpertSigningFailed;
        _ = _settingsStore.EnsureDefaultFolder();
        ApplySettingsSnapshot(store.Current);
    }

    private void DisposeSettings()
    {
        if (_settingsStore is not null)
        {
            _settingsStore.Changed -= OnSettingsStoreChanged;
            _settingsStore.ExpertSigningFailed -= OnExpertSigningFailed;
        }
    }

    private void OnSettingsStoreChanged(object? sender, BimproxySettings updated) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            NotifyPrivacy();

            if (_liveViewEnabled != updated.LiveViewEnabled)
            {
                _liveViewEnabled = updated.LiveViewEnabled;
                OnPropertyChanged(nameof(LiveViewEnabled));
            }

            if (_centralActionsEnabled != updated.CentralActionsEnabled)
            {
                _centralActionsEnabled = updated.CentralActionsEnabled;
                OnPropertyChanged(nameof(CentralActionsEnabled));
            }

            ApprovalModeSettings approval = updated.EffectiveApprovalMode;
            if (_approvalModeEnabled != approval.Enabled)
            {
                _approvalModeEnabled = approval.Enabled;
                OnPropertyChanged(nameof(ApprovalModeEnabled));
            }

            if (_approvalModeWrite != approval.Write)
            {
                _approvalModeWrite = approval.Write;
                OnPropertyChanged(nameof(ApprovalModeWrite));
            }

            if (_approvalModeDestructive != approval.Destructive)
            {
                _approvalModeDestructive = approval.Destructive;
                OnPropertyChanged(nameof(ApprovalModeDestructive));
            }

            if (_approvalModeScript != approval.Script)
            {
                _approvalModeScript = approval.Script;
                OnPropertyChanged(nameof(ApprovalModeScript));
            }

            if (_approvalDestructiveScope != approval.DestructiveScope)
            {
                _approvalDestructiveScope = approval.DestructiveScope;
                NotifyApprovalScopeChanged();
            }

            NotifyDeleteLimitUse();
            RefreshExpertFromSettings();
        });

    private void ApplySettingsSnapshot(BimproxySettings settings)
    {
        WriteThresholds current = settings.EffectiveThresholds;
        _maxDeleteThresholdText = current.MaxDeleteWithoutConfirm.ToString(CultureInfo.InvariantCulture);
        _maxModifyThresholdText = current.MaxModifyWithoutConfirm.ToString(CultureInfo.InvariantCulture);
        _liveViewEnabled = settings.LiveViewEnabled;
        _centralActionsEnabled = settings.CentralActionsEnabled;
        ApprovalModeSettings approval = settings.EffectiveApprovalMode;
        _approvalModeEnabled = approval.Enabled;
        _approvalModeWrite = approval.Write;
        _approvalModeDestructive = approval.Destructive;
        _approvalModeScript = approval.Script;
        _approvalDestructiveScope = approval.DestructiveScope;
        NotifyApprovalScopeChanged();
        ThresholdsValidationError = null;
        OnPropertyChanged(nameof(MaxDeleteThresholdText));
        OnPropertyChanged(nameof(MaxModifyThresholdText));

        CircuitBreakerSettings breaker = settings.EffectiveCircuitBreaker;
        _circuitMaxIdenticalText = breaker.MaxIdenticalCallsInWindow.ToString(CultureInfo.InvariantCulture);
        _circuitMaxFailuresText = breaker.MaxConsecutiveFailures.ToString(CultureInfo.InvariantCulture);
        _circuitMaxCallsPerMinuteText = breaker.MaxCallsPerMinute.ToString(CultureInfo.InvariantCulture);
        CircuitBreakerValidationError = null;
        OnPropertyChanged(nameof(CircuitMaxIdenticalText));
        OnPropertyChanged(nameof(CircuitMaxFailuresText));
        OnPropertyChanged(nameof(CircuitMaxCallsPerMinuteText));
        OnPropertyChanged(nameof(LiveViewEnabled));
        OnPropertyChanged(nameof(CentralActionsEnabled));
        OnPropertyChanged(nameof(ApprovalModeEnabled));
        OnPropertyChanged(nameof(ApprovalModeWrite));
        OnPropertyChanged(nameof(ApprovalModeDestructive));
        OnPropertyChanged(nameof(ApprovalModeScript));
        RefreshFolders(settings.EffectiveFiles);
        RefreshExpertFromSettings();
    }

    private void NotifyApprovalScopeChanged()
    {
        OnPropertyChanged(nameof(ApprovalDestructiveScopeIndex));
        NotifyDeleteLimitUse();
    }

    private void NotifyDeleteLimitUse()
    {
        OnPropertyChanged(nameof(IsDeleteLimitUsed));
        OnPropertyChanged(nameof(SettingsApprovalFooter));
    }

    private void PersistApprovalMode()
    {
        if (_settingsStore is null)
        {
            return;
        }

        _ = _settingsStore.UpdateApprovalMode(new ApprovalModeSettings(
            Enabled: _approvalModeEnabled,
            Write: _approvalModeWrite,
            Destructive: _approvalModeDestructive,
            Script: _approvalModeScript,
            DestructiveScope: _approvalDestructiveScope));
    }

    private void TryApplyThresholds()
    {
        bool deleteOk = int.TryParse(_maxDeleteThresholdText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int maxDelete);
        bool modifyOk = int.TryParse(_maxModifyThresholdText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int maxModify);
        if (!deleteOk || !modifyOk || !WriteThresholds.TryCreate(maxDelete, maxModify, out WriteThresholds? validated, _settingsStore?.Current.EffectiveThresholds.CumulativeWindowMinutes ?? WriteThresholds.DefaultCumulativeWindowMinutes))
        {
            ThresholdsValidationError = UiStrings.Get("Settings_ThresholdsInvalid");
            return;
        }

        ThresholdsValidationError = null;
        _ = _settingsStore?.UpdateThresholds(validated!);
    }

    private void TryApplyCircuitBreakerSettings()
    {
        bool identicalOk = int.TryParse(_circuitMaxIdenticalText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int maxIdentical);
        bool failuresOk = int.TryParse(_circuitMaxFailuresText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int maxFailures);
        bool rateOk = int.TryParse(_circuitMaxCallsPerMinuteText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int maxRate);
        int cooldown = _settingsStore?.Current.EffectiveCircuitBreaker.CooldownSeconds ?? CircuitBreakerSettings.DefaultCooldownSeconds;
        if (!identicalOk || !failuresOk || !rateOk
            || !CircuitBreakerSettings.TryCreate(maxIdentical, maxFailures, maxRate, cooldown, out CircuitBreakerSettings? validated))
        {
            CircuitBreakerValidationError = UiStrings.Get("Settings_CircuitBreakerInvalid");
            return;
        }

        CircuitBreakerValidationError = null;
        _ = _settingsStore?.UpdateCircuitBreaker(validated!);
    }
}
