// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using BIMproxy.Core.Expert;
using BIMproxy.Revit.UI.Resources;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>One dialog rule shown in the Expert mode settings: the text that identifies a dialog, and the answer given to it.</summary>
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
        _button = RuleAnswers.Normalize(button);
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        if (remove is null)
        {
            throw new ArgumentNullException(nameof(remove));
        }

        Answers = RuleAnswers.Options(key => UiStrings.Get(key));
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
                OnPropertyChanged(nameof(RemoveAutomationName));
                _changed(this);
            }
        }
    }

    /// <summary>
    /// Gets or sets the name of the button pressed for the dialog. The picker writes the chosen name; a name that is
    /// not a known button (or no selection) leaves the answer as it is.
    /// </summary>
    public string Button
    {
        get => _button;
        set
        {
            string selected = RuleAnswers.Select(_button, value);
            if (!string.Equals(_button, selected, StringComparison.Ordinal))
            {
                _button = selected;
                OnPropertyChanged();
                _changed(this);
            }
        }
    }

    /// <summary>Gets the answers the picker offers: every known button, with its text in the language of the window.</summary>
    public IReadOnlyList<RuleAnswerOption> Answers { get; }

    /// <summary>Gets the accessible name of the pattern box.</summary>
    public string PatternLabel => UiStrings.Get("Settings_ExpertRulePatternHeader");

    /// <summary>Gets the accessible name of the answer picker.</summary>
    public string AnswerLabel => UiStrings.Get("Settings_ExpertRuleAnswerAutomation");

    /// <summary>Gets the name of the remove button.</summary>
    public string RemoveLabel => UiStrings.Get("Settings_ExpertRuleRemove");

    /// <summary>Gets the accessible name of the remove button: it says which rule goes.</summary>
    public string RemoveAutomationName => string.IsNullOrWhiteSpace(_pattern) ? RemoveLabel : RemoveLabel + " " + _pattern.Trim();

    /// <summary>Gets the command that removes the rule.</summary>
    public ICommand RemoveCommand { get; }

    /// <summary>Gets a value indicating whether the rule can be saved (a pattern and a known button).</summary>
    public bool IsComplete => !string.IsNullOrWhiteSpace(_pattern);

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
