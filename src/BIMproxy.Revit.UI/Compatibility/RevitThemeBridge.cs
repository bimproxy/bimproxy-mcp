// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace BIMproxy.Revit.UI.Compatibility;

/// <summary>
/// Bridges Revit's UI theme (<c>UIThemeManager.CurrentTheme</c>, <c>ThemeChanged</c>) and main window handle across
/// Revit 2024-2027.
/// </summary>
public sealed class RevitThemeBridge : IDisposable
{
    private readonly UIControlledApplication? _application;
    private bool _disposed;

    /// <summary>Initializes a new instance subscribed to Revit's theme-changed event.</summary>
    public RevitThemeBridge(UIControlledApplication application)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _application.ThemeChanged += OnRevitThemeChanged;
    }

    /// <summary>Raised when Revit notifies that its UI theme changed.</summary>
    public event EventHandler<bool>? DarkThemeChanged;

    /// <summary>Returns whether Revit is currently using the Dark UI theme.</summary>
    public static bool IsRevitDarkTheme() => UIThemeManager.CurrentTheme == UITheme.Dark;

    /// <summary>Returns Revit's native main window handle.</summary>
    public static IntPtr GetMainWindowHandle(UIControlledApplication application)
    {
        if (application is null)
        {
            throw new ArgumentNullException(nameof(application));
        }

        return application.MainWindowHandle;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_application is not null)
        {
            _application.ThemeChanged -= OnRevitThemeChanged;
        }
    }

    private void OnRevitThemeChanged(object? sender, ThemeChangedEventArgs e) =>
        DarkThemeChanged?.Invoke(this, IsRevitDarkTheme());
}
