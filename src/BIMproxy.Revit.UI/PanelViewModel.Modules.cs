// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.ObjectModel;
using BIMproxy.Core.Expert;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>
/// Saved script modules part of the view model (ADR 0037 section 4): the user sees every module, reads its code on demand and
/// deletes it. Nothing here stores a module: that takes the user's click on the approval card.
/// </summary>
public sealed partial class PanelViewModel
{
    private static readonly ObservableCollection<ScriptModuleRow> NoModules = [];

    private ScriptModuleStore? _moduleStore;
    private ScriptModulesModel? _modules;

    /// <summary>Gets the saved modules shown in the Expert mode settings.</summary>
    public ObservableCollection<ScriptModuleRow> ScriptModules => _modules?.Rows ?? NoModules;

    /// <summary>Gets a value indicating whether there is no saved module.</summary>
    public bool ScriptModulesEmpty => _modules?.IsEmpty ?? true;

    /// <summary>Gets the title of the group of saved modules.</summary>
    public string SettingsModulesTitle => UiStrings.Get("Settings_ModulesTitle");

    /// <summary>Gets the help text of the group of saved modules.</summary>
    public string SettingsModulesHelp => UiStrings.Get("Settings_ModulesHelp");

    /// <summary>Gets the text shown when there is no saved module.</summary>
    public string SettingsModulesEmpty => UiStrings.Get("Settings_ModulesEmpty");

    /// <summary>Attaches the store of the saved modules; the list follows it.</summary>
    public void AttachModules(ScriptModuleStore store)
    {
        if (_moduleStore is not null)
        {
            _moduleStore.Changed -= OnModulesChanged;
        }

        _moduleStore = store ?? throw new ArgumentNullException(nameof(store));
        _modules = new ScriptModulesModel(store, key => UiStrings.Get(key));
        _modules.Rows.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ScriptModulesEmpty));
        _moduleStore.Changed += OnModulesChanged;
        OnPropertyChanged(nameof(ScriptModules));
        OnPropertyChanged(nameof(ScriptModulesEmpty));
    }

    private void OnModulesChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvokeSafe(() => _modules?.Refresh());

    private void DisposeModules()
    {
        if (_moduleStore is not null)
        {
            _moduleStore.Changed -= OnModulesChanged;
        }
    }
}
