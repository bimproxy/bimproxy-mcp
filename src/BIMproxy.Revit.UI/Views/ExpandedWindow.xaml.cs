// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Overlay;
using BIMproxy.Revit.UI.Themes;

namespace BIMproxy.Revit.UI.Views;

/// <summary>Modeless expanded BIMproxy window owned by Revit's main window (docs/contributing/ui-design.md §5, §8).</summary>
public partial class ExpandedWindow : Window
{
    /// <summary>Initializes a new instance.</summary>
    public ExpandedWindow()
    {
        ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }

    /// <summary>Binds this window's native owner to Revit's main window handle.</summary>
    public void SetRevitOwner(IntPtr ownerHandle)
    {
        if (ownerHandle != IntPtr.Zero)
        {
            _ = new WindowInteropHelper(this) { Owner = ownerHandle };
        }
    }

    /// <summary>Gives the title bar the colour of the page: Windows draws it white otherwise, even on a dark page.</summary>
    public void ApplyTitleBar(BimproxyTheme theme)
    {
        IntPtr handle = new WindowInteropHelper(this).EnsureHandle();
        int dark = theme == BimproxyTheme.Dark ? 1 : 0;
        _ = NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DwmUseImmersiveDarkMode, ref dark, sizeof(int));

        // High contrast keeps the colours of Windows.
        int caption = theme != BimproxyTheme.HighContrast && TryFindResource("Bn.Bg") is SolidColorBrush { Color: var page }
            ? page.R | (page.G << 8) | (page.B << 16)
            : NativeMethods.DwmDefaultColor;
        _ = NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DwmCaptionColor, ref caption, sizeof(int));
    }

    /// <summary>Restores saved size and position from <see cref="UiPreferences"/>, clamped inside the virtual screen.</summary>
    public void RestoreGeometry(UiPreferences preferences)
    {
        if (preferences is null)
        {
            throw new ArgumentNullException(nameof(preferences));
        }

        Width = Math.Max(UiPreferences.MinWindowWidth, preferences.WindowWidth);
        Height = Math.Max(UiPreferences.MinWindowHeight, preferences.WindowHeight);

        if (preferences.WindowLeft is { } left && preferences.WindowTop is { } top)
        {
            double virtualLeft = SystemParameters.VirtualScreenLeft;
            double virtualTop = SystemParameters.VirtualScreenTop;
            double virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            double virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

            if (left >= virtualLeft - 100 && left + 100 <= virtualRight
                && top >= virtualTop && top + 100 <= virtualBottom)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }
    }
}
