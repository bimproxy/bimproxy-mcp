// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using BIMproxy.Core.Expert;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>One saved script module shown in the Expert mode settings.</summary>
public sealed class ScriptModuleRow : INotifyPropertyChanged
{
    private readonly Func<string, string> _text;
    private string? _code;

    internal ScriptModuleRow(string name, string purpose, string details, bool isValid, Func<string, string> text, Action<ScriptModuleRow> toggleCode, Action<ScriptModuleRow> delete)
    {
        Name = name;
        Purpose = purpose;
        Details = details;
        IsValid = isValid;
        _text = text;
        ShowCodeCommand = new RelayCommand(() => toggleCode(this), () => IsValid);
        DeleteCommand = new RelayCommand(() => delete(this));
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the name of the module (the file name for an invalid file).</summary>
    public string Name { get; }

    /// <summary>Gets what the module does, as the user read it when approving; empty for an invalid file.</summary>
    public string Purpose { get; }

    /// <summary>Gets the date and the mode, or why the file is invalid.</summary>
    public string Details { get; }

    /// <summary>Gets a value indicating whether the signature and the hash of the file verified.</summary>
    public bool IsValid { get; }

    /// <summary>Gets a value indicating whether a purpose is shown.</summary>
    public bool HasPurpose => Purpose.Length > 0;

    /// <summary>Gets the code, once the user asked to see it; null until then.</summary>
    public string? Code
    {
        get => _code;
        internal set
        {
            if (!string.Equals(_code, value, StringComparison.Ordinal))
            {
                _code = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsCodeShown));
                OnPropertyChanged(nameof(ShowCodeLabel));
            }
        }
    }

    /// <summary>Gets a value indicating whether the code is on screen.</summary>
    public bool IsCodeShown => _code is not null;

    /// <summary>Gets the label of the button that shows or hides the code.</summary>
    public string ShowCodeLabel => _text(IsCodeShown ? "Settings_ModuleHideCode" : "Settings_ModuleShowCode");

    /// <summary>Gets the label of the delete button.</summary>
    public string DeleteLabel => _text("Settings_ModuleDelete");

    /// <summary>Gets the accessible name of the code box.</summary>
    public string CodeAutomationName => _text("Settings_ModuleCodeAutomation") + " " + Name;

    /// <summary>Gets the accessible name of the delete button.</summary>
    public string DeleteAutomationName => DeleteLabel + " " + Name;

    /// <summary>Gets the command that shows or hides the code.</summary>
    public ICommand ShowCodeCommand { get; }

    /// <summary>Gets the command that deletes the module.</summary>
    public ICommand DeleteCommand { get; }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The saved script modules of the Expert mode settings (ADR 0037 section 4): the list, the code on demand and the delete. It only
/// reads the store and deletes from it: a module is stored by the handler, after the user approved it on a card.
/// </summary>
public sealed class ScriptModulesModel
{
    private readonly ScriptModuleStore _store;
    private readonly Func<string, string> _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="store">The store of modules</param>
    /// <param name="text">Gets a localized string by resource key</param>
    public ScriptModulesModel(ScriptModuleStore store, Func<string, string> text)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        Refresh();
    }

    /// <summary>Gets the rows, by name.</summary>
    public ObservableCollection<ScriptModuleRow> Rows { get; } = [];

    /// <summary>Gets a value indicating whether there is no module.</summary>
    public bool IsEmpty => Rows.Count == 0;

    /// <summary>Reads the store again; a row whose code was shown keeps showing it when the module is still valid.</summary>
    public void Refresh()
    {
        string[] shown = [.. Rows.Where(row => row.IsCodeShown).Select(row => row.Name)];
        Rows.Clear();
        foreach (ScriptModuleEntry entry in _store.List())
        {
            string details = entry.Module is { } module
                ? module.SavedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + " · " + _text(module.Mode == "write" ? "Settings_ModuleModeWrite" : "Settings_ModuleModeRead")
                : _text("Settings_ModuleInvalid");
            var row = new ScriptModuleRow(entry.Name, entry.Module?.Purpose ?? string.Empty, details, entry.IsValid, _text, ToggleCode, Delete);
            if (entry.Module is { } kept && Array.IndexOf(shown, kept.Name) >= 0)
            {
                row.Code = kept.Code;
            }

            Rows.Add(row);
        }
    }

    private void ToggleCode(ScriptModuleRow row)
    {
        if (row.IsCodeShown)
        {
            row.Code = null;
            return;
        }

        // Read again from the store, verified: what is shown is what would run.
        if (_store.TryGet(row.Name, out ScriptModule? module) == ScriptModuleProblem.None && module is not null)
        {
            row.Code = module.Code;
            return;
        }

        Refresh();
    }

    private void Delete(ScriptModuleRow row)
    {
        _ = _store.Delete(row.Name);
        Refresh();
    }
}
