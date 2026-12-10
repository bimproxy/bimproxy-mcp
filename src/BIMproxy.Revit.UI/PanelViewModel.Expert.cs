// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using BIMproxy.Core.Expert;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>
/// Expert mode part of the view model (ADR 0027): free C# scripts and answers to Revit dialogs. Everything here changes the live
/// settings store and nothing else changes them: the AI has no tool for it. Turning scripts on goes through a clear warning first.
/// </summary>
public sealed partial class PanelViewModel
{
    /// <summary>The step that waits for the user's confirmation in the expert settings (nothing changes before the user confirms).</summary>
    private enum ExpertConfirmKind
    {
        None,
        TurnOn,
        Trust,
        Files,
        Programs,
    }

    private readonly ObservableCollection<ExpertRuleRow> _expertRules = [];
    private ExpertMode? _pendingExpertMode;
    private ExpertConfirmKind _pendingConfirm;
    private bool _expertSigningFailed;
    private ICommand? _setExpertModeCommand;
    private ICommand? _confirmExpertCommand;
    private ICommand? _cancelExpertCommand;
    private ICommand? _setDialogModeCommand;
    private ICommand? _addExpertRuleCommand;

    /// <summary>Gets the dialog rules shown in the Expert mode settings.</summary>
    public ObservableCollection<ExpertRuleRow> ExpertRules => _expertRules;

    /// <summary>Gets the Expert mode section header.</summary>
    public string SettingsExpertSection => UiStrings.Get("Settings_ExpertSection");

    /// <summary>Gets the sentence that introduces expert mode.</summary>
    public string SettingsExpertIntro => UiStrings.Get("Settings_ExpertIntro");

    /// <summary>Gets the label of the scripts choice.</summary>
    public string SettingsExpertModeLabel => UiStrings.Get("Settings_ExpertModeLabel");

    /// <summary>Gets the description of the scripts choice.</summary>
    public string SettingsExpertModeDescription => UiStrings.Get("Settings_ExpertModeDescription");

    /// <summary>Gets the label of the Off choice.</summary>
    public string SettingsExpertModeOff => UiStrings.Get("Settings_ExpertModeOff");

    /// <summary>Gets the label of the Ask each time choice.</summary>
    public string SettingsExpertModeAsk => UiStrings.Get("Settings_ExpertModeAsk");

    /// <summary>Gets the label of the Trust until Revit closes choice.</summary>
    public string SettingsExpertModeTrust => UiStrings.Get("Settings_ExpertModeTrust");

    /// <summary>Gets the title of the warning shown before scripts are turned on.</summary>
    public string SettingsExpertWarningTitle => UiStrings.Get("Settings_ExpertWarning" + ConfirmKeySuffix() + "Title");

    /// <summary>Gets the body of the warning shown before scripts are turned on.</summary>
    public string SettingsExpertWarningBody => UiStrings.Get("Settings_ExpertWarning" + ConfirmKeySuffix() + "Body");

    /// <summary>Gets the label of the button that confirms the warning.</summary>
    public string SettingsExpertWarningConfirm => UiStrings.Get("Settings_ExpertWarning" + ConfirmKeySuffix() + "Confirm");

    /// <summary>Gets the persistent message shown when expert mode could not be turned on because its settings could not be signed.</summary>
    public string SettingsExpertSigningFailed => UiStrings.Get("Settings_ExpertSigningFailed");

    /// <summary>Gets a value indicating whether the signing failure message is displayed (until a change succeeds).</summary>
    public bool ExpertSigningFailedVisible => _expertSigningFailed;

    /// <summary>Gets a value indicating whether the confirmation of a permission (files and network, programs) is displayed.</summary>
    public bool ExpertPermissionWarningVisible => _pendingConfirm is ExpertConfirmKind.Files or ExpertConfirmKind.Programs;

    /// <summary>Gets the label of the button that cancels the warning.</summary>
    public string SettingsExpertWarningCancel => UiStrings.Get("Settings_ExpertWarningCancel");

    /// <summary>Gets the label of the files and network permission.</summary>
    public string SettingsExpertFilesLabel => UiStrings.Get("Settings_ExpertFilesLabel");

    /// <summary>Gets the description of the files and network permission.</summary>
    public string SettingsExpertFilesDescription => UiStrings.Get("Settings_ExpertFilesDescription");

    /// <summary>Gets the label of the programs permission.</summary>
    public string SettingsExpertProgramsLabel => UiStrings.Get("Settings_ExpertProgramsLabel");

    /// <summary>Gets the description of the programs permission.</summary>
    public string SettingsExpertProgramsDescription => UiStrings.Get("Settings_ExpertProgramsDescription");

    /// <summary>Gets the title of the group of the two script permissions.</summary>
    public string SettingsExpertPermissionsSection => UiStrings.Get("Settings_ExpertPermissionsSection");

    /// <summary>Gets the title of the group of the answers to Revit dialogs.</summary>
    public string SettingsExpertDialogsSection => UiStrings.Get("Settings_ExpertDialogsSection");

    /// <summary>Gets the label of the dialog answers choice.</summary>
    public string SettingsExpertDialogsLabel => UiStrings.Get("Settings_ExpertDialogsLabel");

    /// <summary>Gets the description of the dialog answers choice.</summary>
    public string SettingsExpertDialogsDescription => UiStrings.Get("Settings_ExpertDialogsDescription");

    /// <summary>Gets the label of the Never choice.</summary>
    public string SettingsExpertDialogsNever => UiStrings.Get("Settings_ExpertDialogsNever");

    /// <summary>Gets the label of the With my rules choice.</summary>
    public string SettingsExpertDialogsRules => UiStrings.Get("Settings_ExpertDialogsRules");

    /// <summary>Gets the label of the As the AI decides choice.</summary>
    public string SettingsExpertDialogsAi => UiStrings.Get("Settings_ExpertDialogsAi");

    /// <summary>Gets the title of the dialog rules list.</summary>
    public string SettingsExpertRulesTitle => UiStrings.Get("Settings_ExpertRulesTitle");

    /// <summary>Gets the help text of the dialog rules list.</summary>
    public string SettingsExpertRulesHelp => UiStrings.Get("Settings_ExpertRulesHelp");

    /// <summary>Gets the text shown when there is no rule.</summary>
    public string SettingsExpertRulesEmpty => UiStrings.Get("Settings_ExpertRulesEmpty");

    /// <summary>Gets the label of the button that adds a rule.</summary>
    public string SettingsExpertRuleAdd => UiStrings.Get("Settings_ExpertRuleAdd");

    /// <summary>Gets a value indicating whether scripts are off.</summary>
    public bool IsExpertOff => CurrentExpert.Mode == ExpertMode.Off;

    /// <summary>Gets a value indicating whether every script asks the user first.</summary>
    public bool IsExpertAsk => CurrentExpert.Mode == ExpertMode.AskEachTime;

    /// <summary>Gets a value indicating whether scripts are trusted until Revit closes.</summary>
    public bool IsExpertTrust => CurrentExpert.Mode == ExpertMode.TrustUntilRevitCloses;

    /// <summary>Gets a value indicating whether scripts may run at all (the permissions are shown only then).</summary>
    public bool IsExpertOn => CurrentExpert.ScriptsEnabled;

    /// <summary>Gets a value indicating whether the warning before turning scripts on is displayed.</summary>
    public bool ExpertWarningVisible => _pendingConfirm is ExpertConfirmKind.TurnOn or ExpertConfirmKind.Trust;

    /// <summary>Gets a value indicating whether dialogs are never answered.</summary>
    public bool IsDialogsNever => CurrentExpert.DialogAnswers == DialogAnswerMode.Never;

    /// <summary>Gets a value indicating whether dialogs are answered with the user's rules.</summary>
    public bool IsDialogsRules => CurrentExpert.DialogAnswers == DialogAnswerMode.WithMyRules;

    /// <summary>Gets a value indicating whether the AI may register dialog answers.</summary>
    public bool IsDialogsAi => CurrentExpert.DialogAnswers == DialogAnswerMode.AsTheAiDecides;

    /// <summary>Gets a value indicating whether the rules are shown (dialogs are answered in some way).</summary>
    public bool ExpertRulesVisible => CurrentExpert.DialogAnswers != DialogAnswerMode.Never;

    /// <summary>Gets a value indicating whether no rule exists yet.</summary>
    public bool ExpertHasNoRules => _expertRules.Count == 0;

    /// <summary>Gets or sets whether scripts may write files and use the network.</summary>
    public bool ExpertAllowFilesAndNetwork
    {
        get => CurrentExpert.AllowFilesAndNetwork;
        set
        {
            if (CurrentExpert.AllowFilesAndNetwork == value)
            {
                return;
            }

            if (value)
            {
                // Full access to the files is in practice full trust: it never switches on with one click.
                AskExpertConfirmation(ExpertConfirmKind.Files);
                return;
            }

            ApplyExpert(CurrentExpert.WithPermissions(false, CurrentExpert.AllowPrograms));
            OnPropertyChanged();
        }
    }

    /// <summary>Gets or sets whether scripts may start programs.</summary>
    public bool ExpertAllowPrograms
    {
        get => CurrentExpert.AllowPrograms;
        set
        {
            if (CurrentExpert.AllowPrograms == value)
            {
                return;
            }

            if (value)
            {
                AskExpertConfirmation(ExpertConfirmKind.Programs);
                return;
            }

            ApplyExpert(CurrentExpert.WithPermissions(CurrentExpert.AllowFilesAndNetwork, false));
            OnPropertyChanged();
        }
    }

    /// <summary>Gets the command that chooses the scripts mode; the parameter is <c>off</c>, <c>ask</c> or <c>trust</c>.</summary>
    public ICommand SetExpertModeCommand => _setExpertModeCommand ??= new RelayCommand(parameter => SetExpertMode(parameter as string));

    /// <summary>Gets the command that confirms the warning and turns scripts on.</summary>
    public ICommand ConfirmExpertCommand => _confirmExpertCommand ??= new RelayCommand(ConfirmExpertMode);

    /// <summary>Gets the command that cancels the warning.</summary>
    public ICommand CancelExpertCommand => _cancelExpertCommand ??= new RelayCommand(CancelExpertMode);

    /// <summary>Gets the command that chooses how dialogs are answered; the parameter is <c>never</c>, <c>rules</c> or <c>ai</c>.</summary>
    public ICommand SetDialogModeCommand => _setDialogModeCommand ??= new RelayCommand(parameter => SetDialogMode(parameter as string));

    /// <summary>Gets the command that adds an empty dialog rule.</summary>
    public ICommand AddExpertRuleCommand => _addExpertRuleCommand ??= new RelayCommand(AddExpertRule);

    private ExpertSettings CurrentExpert => _settingsStore?.Current.EffectiveExpert ?? ExpertSettings.Default;

    private void SetExpertMode(string? name)
    {
        ExpertMode requested = name switch
        {
            "ask" => ExpertMode.AskEachTime,
            "trust" => ExpertMode.TrustUntilRevitCloses,
            _ => ExpertMode.Off,
        };

        if (requested == CurrentExpert.Mode)
        {
            return;
        }

        // Switching scripts on from Off, and moving to "trust" (scripts run without being read), always go through a warning;
        // only switching off, or going back from trust to ask, is immediate.
        if (requested == ExpertMode.TrustUntilRevitCloses)
        {
            _pendingExpertMode = requested;
            _pendingConfirm = CurrentExpert.Mode == ExpertMode.Off ? ExpertConfirmKind.TurnOn : ExpertConfirmKind.Trust;
            NotifyExpert();
            return;
        }

        if (CurrentExpert.Mode == ExpertMode.Off && requested != ExpertMode.Off)
        {
            _pendingExpertMode = requested;
            _pendingConfirm = ExpertConfirmKind.TurnOn;
            NotifyExpert();
            return;
        }

        ClearExpertConfirmation();
        ApplyExpert(CurrentExpert.WithMode(requested));
        NotifyExpert();
    }

    private void AskExpertConfirmation(ExpertConfirmKind kind)
    {
        _pendingExpertMode = null;
        _pendingConfirm = kind;

        // The switch already moved on screen: bring it back, the change happens only on confirmation.
        _dispatcher.BeginInvokeSafe(NotifyExpert);
    }

    private void ConfirmExpertMode()
    {
        ExpertConfirmKind kind = _pendingConfirm;
        ExpertMode? mode = _pendingExpertMode;
        ClearExpertConfirmation();
        switch (kind)
        {
            case ExpertConfirmKind.TurnOn or ExpertConfirmKind.Trust when mode is { } requested:
                ApplyExpert(CurrentExpert.WithMode(requested));
                break;
            case ExpertConfirmKind.Files:
                ApplyExpert(CurrentExpert.WithPermissions(true, CurrentExpert.AllowPrograms));
                break;
            case ExpertConfirmKind.Programs:
                ApplyExpert(CurrentExpert.WithPermissions(CurrentExpert.AllowFilesAndNetwork, true));
                break;
            default:
                break;
        }

        NotifyExpert();
    }

    private void CancelExpertMode()
    {
        ClearExpertConfirmation();
        NotifyExpert();
    }

    private void ClearExpertConfirmation()
    {
        _pendingExpertMode = null;
        _pendingConfirm = ExpertConfirmKind.None;
    }

    // The settings store reports a failure to sign through an event too: a change that is saved clears the persistent message.
    private void ApplyExpert(ExpertSettings expert)
    {
        if (_settingsStore is not null && _settingsStore.UpdateExpert(expert))
        {
            _expertSigningFailed = false;
        }
    }

    private string ConfirmKeySuffix() => _pendingConfirm switch
    {
        ExpertConfirmKind.Trust => "Trust",
        ExpertConfirmKind.Files => "Files",
        ExpertConfirmKind.Programs => "Programs",
        _ => string.Empty,
    };

    private void SetDialogMode(string? name)
    {
        DialogAnswerMode requested = name switch
        {
            "rules" => DialogAnswerMode.WithMyRules,
            "ai" => DialogAnswerMode.AsTheAiDecides,
            _ => DialogAnswerMode.Never,
        };

        if (requested != CurrentExpert.DialogAnswers)
        {
            ApplyExpert(CurrentExpert.WithDialogAnswers(requested));
            NotifyExpert();
        }
    }

    private void AddExpertRule()
    {
        _expertRules.Add(new ExpertRuleRow(string.Empty, RuleAnswers.Default, OnExpertRuleChanged, RemoveExpertRule));
        OnPropertyChanged(nameof(ExpertHasNoRules));
    }

    private void RemoveExpertRule(ExpertRuleRow row)
    {
        _ = _expertRules.Remove(row);
        OnPropertyChanged(nameof(ExpertHasNoRules));
        PersistExpertRules();
    }

    private void OnExpertRuleChanged(ExpertRuleRow row) => PersistExpertRules();

    private void PersistExpertRules()
    {
        DialogRule[] rules = _expertRules
            .Where(row => row.IsComplete)
            .Select(row => new DialogRule(row.Pattern.Trim(), row.Button))
            .Take(ExpertSettings.MaxRules)
            .ToArray();
        if (!CurrentExpert.DialogRules.SequenceEqual(rules))
        {
            ApplyExpert(CurrentExpert.WithRules(rules));
        }
    }

    // The settings changed (by this panel, or by the add-in at start): show them.
    private void RefreshExpertFromSettings()
    {
        IReadOnlyList<DialogRule> rules = CurrentExpert.DialogRules;
        DialogRule[] shown = _expertRules.Where(row => row.IsComplete).Select(row => new DialogRule(row.Pattern.Trim(), row.Button)).ToArray();
        if (!shown.SequenceEqual(rules))
        {
            _expertRules.Clear();
            foreach (DialogRule rule in rules)
            {
                _expertRules.Add(new ExpertRuleRow(rule.Pattern, rule.Button, OnExpertRuleChanged, RemoveExpertRule));
            }
        }

        if (CurrentExpert.Mode != ExpertMode.Off && _pendingConfirm == ExpertConfirmKind.TurnOn)
        {
            ClearExpertConfirmation();
        }

        NotifyExpert();
    }

    private void OnExpertSigningFailed(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            ClearExpertConfirmation();
            _expertSigningFailed = true;

            // The toast disappears in a few seconds: the same message stays in the expert settings until a change succeeds.
            ShowToast(UiStrings.Get("Settings_ExpertSigningFailed"));
            NotifyExpert();
        });

    private void NotifyExpert()
    {
        OnPropertyChanged(nameof(IsExpertOff));
        OnPropertyChanged(nameof(IsExpertAsk));
        OnPropertyChanged(nameof(IsExpertTrust));
        OnPropertyChanged(nameof(IsExpertOn));
        OnPropertyChanged(nameof(ExpertWarningVisible));
        OnPropertyChanged(nameof(ExpertPermissionWarningVisible));
        OnPropertyChanged(nameof(ExpertSigningFailedVisible));
        OnPropertyChanged(nameof(SettingsExpertWarningTitle));
        OnPropertyChanged(nameof(SettingsExpertWarningBody));
        OnPropertyChanged(nameof(SettingsExpertWarningConfirm));
        OnPropertyChanged(nameof(IsDialogsNever));
        OnPropertyChanged(nameof(IsDialogsRules));
        OnPropertyChanged(nameof(IsDialogsAi));
        OnPropertyChanged(nameof(ExpertRulesVisible));
        OnPropertyChanged(nameof(ExpertHasNoRules));
        OnPropertyChanged(nameof(ExpertAllowFilesAndNetwork));
        OnPropertyChanged(nameof(ExpertAllowPrograms));
        NotifySettingsSummaries();
    }
}
