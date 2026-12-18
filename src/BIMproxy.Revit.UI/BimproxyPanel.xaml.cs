// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BIMproxy.Revit.UI;

/// <summary>Compact BIMproxy dockable panel (docs/contributing/ui-design.md §5). Pure view: keyboard zone cycling only.</summary>
public partial class BimproxyPanel : UserControl
{
    private int _zoneIndex;

    /// <summary>Initializes a new instance.</summary>
    public BimproxyPanel()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
        GotKeyboardFocus += (_, _) => AcknowledgeErrors();
        MouseDown += (_, _) => AcknowledgeErrors();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                AcknowledgeErrors();
            }
        };
    }

    private void AcknowledgeErrors()
    {
        if (DataContext is PanelViewModel vm)
        {
            vm.AcknowledgeErrors();
        }
    }

    private void OnPanelPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F6)
        {
            return;
        }

        FrameworkElement[] zones = [HeaderZone, AccessZone, NeedsYouZone, RecentZone];
        int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
        for (int attempt = 0; attempt < zones.Length; attempt++)
        {
            _zoneIndex = (_zoneIndex + step + zones.Length) % zones.Length;
            FrameworkElement candidate = zones[_zoneIndex];
            if (candidate.Visibility == Visibility.Visible && candidate.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)))
            {
                e.Handled = true;
                return;
            }
        }
    }
}
