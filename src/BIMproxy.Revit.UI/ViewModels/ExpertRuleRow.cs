// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using BIMproxy.Core.Expert;
using BIMproxy.Revit.UI.Resources;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>One dialog rule shown in the Expert mode settings: the text that identifies a dialog, and the button pressed for it.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "WPF data binding requires instance properties on the view model.")]
public sealed class ExpertRuleRow : INotifyPropertyChanged
{
    private readonly Action<ExpertRuleRow> _changed;
    private string _pattern;
    private string _button;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="pattern">Dialog id or part of its text.</param>
    /// <param name="button">Button name, see <see cref="DialogButtons"/>.</param>
    /// <param name="changed">Called when the rule was edited.</param>
    /// <param name="remove">Called when the user removes the rule.</param>
    public ExpertRuleRow(string pattern, string button, Action<ExpertRuleRow> changed, Action<ExpertRuleRow> remove)
    {
        _pattern = pattern ?? string.Empty;
        _button = DialogButtons.TryGetResultCode(button, out _) ? button.Trim().ToLowerInvariant() : DialogButtons.Names[0];
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        if (remove is null)
        {
            throw new ArgumentNullException(nameof(remove));
        }

        CycleButtonCommand = new RelayCommand(CycleButton);
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets or sets the dialog id or part of the dialog text; '*' stands for any characters.</summary>
    public string Pattern
    {
        get => _pattern;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_pattern, normalized, StringComparison.Ordinal))
            {
                _pattern = normalized;
                OnPropertyChanged();
                _changed(this);
            }
        }
    }

    /// <summary>Gets the button name.</summary>
    public string Button => _button;

    /// <summary>Gets the localized label of the button.</summary>
    public string ButtonLabel => UiStrings.Get("Settings_ExpertButton_" + _button);

    /// <summary>Gets the tooltip of the button (it changes the button).</summary>
    public string ButtonTooltip => UiStrings.Get("Settings_ExpertRuleButtonTooltip");

    /// <summary>Gets the accessible name of the pattern box.</summary>
    public string PatternLabel => UiStrings.Get("Settings_ExpertRulePatternHeader");

    /// <summary>Gets the label of the remove button.</summary>
    public string RemoveLabel => UiStrings.Get("Settings_ExpertRuleRemove");

    /// <summary>Gets the command that selects the next button.</summary>
    public ICommand CycleButtonCommand { get; }

    /// <summary>Gets the command that removes the rule.</summary>
    public ICommand RemoveCommand { get; }

    /// <summary>Gets a value indicating whether the rule can be saved (a pattern and a known button).</summary>
    public bool IsComplete => !string.IsNullOrWhiteSpace(_pattern);

    private void CycleButton()
    {
        int index = Array.FindIndex(DialogButtons.Names.ToArray(), name => string.Equals(name, _button, StringComparison.Ordinal));
        _button = DialogButtons.Names[(index + 1) % DialogButtons.Names.Count];
        OnPropertyChanged(nameof(Button));
        OnPropertyChanged(nameof(ButtonLabel));
        _changed(this);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
