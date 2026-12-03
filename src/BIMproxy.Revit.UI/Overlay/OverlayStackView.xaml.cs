// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace BIMproxy.Revit.UI.Overlay;

/// <summary>The pill and the approval cards under it (one stack at the anchor).</summary>
public partial class OverlayStackView : UserControl
{
    /// <summary>Initializes a new instance.</summary>
    public OverlayStackView()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }

    /// <summary>Raised when the pointer enters (true) or leaves (false) the pill: the timers pause while it is over.</summary>
    public event EventHandler<bool>? HoverChanged;

    /// <summary>Puts the keyboard focus on the first approval card (Tab then reaches its buttons).</summary>
    public void FocusFirstCard()
    {
        if (Cards.ItemContainerGenerator.ContainerFromIndex(0) is not DependencyObject container)
        {
            return;
        }

        _ = FindFocusableCard(container)?.Focus();
    }

    private static UIElement? FindFocusableCard(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is Border { Focusable: true } border)
            {
                return border;
            }

            UIElement? nested = FindFocusableCard(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnPillMouseEnter(object sender, MouseEventArgs e) => HoverChanged?.Invoke(this, true);

    private void OnPillMouseLeave(object sender, MouseEventArgs e) => HoverChanged?.Invoke(this, false);

    // Enter and Escape only act when the card itself has keyboard focus; the overlay never takes focus on its own.
    private void OnCardPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: OverlayApprovalItem item })
        {
            return;
        }

        if (e.Key == Key.Escape && item.RefuseCommand.CanExecute(null))
        {
            item.RefuseCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.OriginalSource is not Button && !item.HasCode && item.ApproveCommand.CanExecute(null))
        {
            item.ApproveCommand.Execute(null);
            e.Handled = true;
        }
    }
}
