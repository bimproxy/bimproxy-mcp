// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI.Views;

/// <summary>
/// Settings page of the BIMproxy window: the main list of grouped rows and its two sub-pages (safety limits, expert
/// mode). Escape and Alt+Left go back from a sub-page; the keyboard focus follows the navigation.
/// </summary>
public partial class SettingsPage : UserControl
{
    private PanelViewModel? _viewModel;
    private SettingsSubPage _shown = SettingsSubPage.Main;

    /// <summary>Initializes a new instance.</summary>
    public SettingsPage()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => Attach(null);
        Loaded += (_, _) => Attach(DataContext as PanelViewModel);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        Attach(e.NewValue as PanelViewModel);

    private void Attach(PanelViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _shown = _viewModel.SettingsSubPage;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null || !string.Equals(e.PropertyName, nameof(PanelViewModel.SettingsSubPage), StringComparison.Ordinal))
        {
            return;
        }

        SettingsSubPage previous = _shown;
        _shown = _viewModel.SettingsSubPage;
        if (!IsKeyboardFocusWithin)
        {
            return;
        }

        // The focused row or button has just been hidden: put the focus where a keyboard user expects it, on the back
        // row of the sub-page that opened, or on the row that had opened the sub-page that closed.
        UIElement? target = _shown switch
        {
            SettingsSubPage.SafetyLimits => SafetyBack,
            SettingsSubPage.Expert => ExpertBack,
            _ => previous == SettingsSubPage.Expert ? ExpertRow : SafetyLimitsRow,
        };
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => target?.Focus()));
    }

    // Escape and Alt+Left go back from a sub-page. While a confirmation card is open, Escape belongs to the card
    // (its Cancel button), so it is left alone.
    private void OnPageKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null || _viewModel.IsSettingsMain)
        {
            return;
        }

        bool altLeft = e.Key == Key.System && e.SystemKey == Key.Left && (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        bool escape = e.Key == Key.Escape && !_viewModel.IsSettingsConfirmationOpen;
        if (altLeft || escape)
        {
            _viewModel.SettingsBackCommand.Execute(null);
            e.Handled = true;
        }
    }
}
