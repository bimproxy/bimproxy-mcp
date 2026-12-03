// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows;
using System.Windows.Interop;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Views;

/// <summary>Modeless expanded BIMproxy window owned by Revit's main window (docs/ui-design.md §5, §8).</summary>
public partial class ExpandedWindow : Window
{
    /// <summary>Initializes a new instance.</summary>
    public ExpandedWindow()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }

    /// <summary>Binds this window's native owner to Revit's main window handle.</summary>
    /// <param name="ownerHandle">Revit main window HWND.</param>
    public void SetRevitOwner(IntPtr ownerHandle)
    {
        if (ownerHandle != IntPtr.Zero)
        {
            _ = new WindowInteropHelper(this) { Owner = ownerHandle };
        }
    }

    /// <summary>Restores saved size and position from <see cref="UiPreferences"/>, clamped inside the virtual screen.</summary>
    /// <param name="preferences">Persisted preferences.</param>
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
