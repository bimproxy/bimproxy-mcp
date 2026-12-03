// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace BIMproxy.Revit.UI.Compatibility;

/// <summary>
/// Compatibility bridge over Revit's UI theme API and main window handle across Revit 2024–2027.
/// <list type="bullet">
///   <item><c>UIThemeManager.CurrentTheme</c> and <c>UITheme</c>: available since Revit 2014.</item>
///   <item><c>UIControlledApplication.ThemeChanged</c>: available since Revit 2022 (Revit 2024+ with <c>ThemeChangedEventArgs</c>).</item>
///   <item><c>UIControlledApplication.MainWindowHandle</c>: available since Revit 2019.</item>
/// </list>
/// </summary>
public sealed class RevitThemeBridge : IDisposable
{
    private readonly UIControlledApplication? _application;
    private bool _disposed;

    /// <summary>Initializes a new instance subscribed to Revit's theme-changed event.</summary>
    /// <param name="application">Revit UI controlled application.</param>
    public RevitThemeBridge(UIControlledApplication application)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _application.ThemeChanged += OnRevitThemeChanged;
    }

    /// <summary>Raised when Revit notifies that its UI theme changed.</summary>
    public event EventHandler<bool>? DarkThemeChanged;

    /// <summary>Returns whether Revit is currently using the Dark UI theme.</summary>
    /// <returns>True when <see cref="UIThemeManager.CurrentTheme"/> is <see cref="UITheme.Dark"/>.</returns>
    public static bool IsRevitDarkTheme() => UIThemeManager.CurrentTheme == UITheme.Dark;

    /// <summary>Returns Revit's native main window handle.</summary>
    /// <param name="application">Revit UI controlled application.</param>
    /// <returns>The HWND of Revit's main window.</returns>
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
