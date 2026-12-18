// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI.Views;

/// <summary>
/// Main content of the expanded BIMproxy window: navigation rail + pages. Also rendered off-screen for
/// screenshots.
/// </summary>
public partial class ExpandedView : UserControl
{
    private static readonly TimeSpan HighlightDebounce = TimeSpan.FromMilliseconds(350);

    private int _zoneIndex;
    private DispatcherTimer? _highlightTimer;

    /// <summary>Initializes a new instance.</summary>
    public ExpandedView()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }

    private void OnHistoryListMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not PanelViewModel vm)
        {
            return;
        }

        ListBoxItem? container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is HistoryListItem { IsDayHeader: false } item)
        {
            _ = vm.HighlightHistoryItemAsync(item);
        }
    }

    private void OnHistoryListKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space or Key.Up or Key.Down))
        {
            return;
        }

        if (DataContext is not PanelViewModel vm)
        {
            return;
        }

        // Enter and Space choose an entry at once; arrows only move through the list.
        _highlightTimer?.Stop();
        if (e.Key is Key.Enter or Key.Space)
        {
            if (vm.SelectedHistoryItem is { IsDayHeader: false } chosen)
            {
                _ = vm.HighlightHistoryItemAsync(chosen);
            }

            return;
        }

        _highlightTimer ??= new DispatcherTimer { Interval = HighlightDebounce };
        _highlightTimer.Tick -= OnHighlightTimerTick;
        _highlightTimer.Tick += OnHighlightTimerTick;
        _highlightTimer.Start();
    }

    private void OnHighlightTimerTick(object? sender, EventArgs e)
    {
        _highlightTimer?.Stop();
        if (DataContext is PanelViewModel vm && vm.SelectedHistoryItem is { IsDayHeader: false } item)
        {
            _ = vm.HighlightHistoryItemAsync(item);
        }
    }

    private static T? FindAncestor<T>(DependencyObject? source)
        where T : DependencyObject
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    // The language menu opens with Enter, Space or an arrow: the arrows alone would switch the language at every press.
    private void OnLanguagePickerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is ComboBox { IsDropDownOpen: false } picker && e.Key is Key.Enter or Key.Space or Key.Up or Key.Down)
        {
            picker.IsDropDownOpen = true;
            e.Handled = true;
        }
    }

    private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F6)
        {
            return;
        }

        FrameworkElement[] zones = [RailZone, ContentZone, DetailZone];
        int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
        for (int attempt = 0; attempt < zones.Length; attempt++)
        {
            _zoneIndex = (_zoneIndex + step + zones.Length) % zones.Length;
            FrameworkElement candidate = zones[_zoneIndex];
            if (candidate.IsVisible && candidate.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)))
            {
                e.Handled = true;
                return;
            }
        }
    }
}
