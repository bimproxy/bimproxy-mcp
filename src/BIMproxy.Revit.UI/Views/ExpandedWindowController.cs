// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Themes;

namespace BIMproxy.Revit.UI.Views;

/// <summary>
/// Owns the lifecycle of the single modeless <see cref="ExpandedWindow"/>: opens/activates on demand, switches
/// mode with Ctrl+E, acknowledges errors on open, and persists window geometry to <c>ui.json</c>.
/// </summary>
public sealed class ExpandedWindowController : IDisposable
{
    private readonly PanelViewModel _viewModel;
    private readonly ThemeManager _themeManager;
    private readonly Dispatcher _dispatcher;
    private ExpandedWindow? _window;
    private bool _disposed;

    /// <summary>Initializes a new instance.</summary>
    public ExpandedWindowController(PanelViewModel viewModel, ThemeManager themeManager, Dispatcher dispatcher)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _viewModel.ExpandRequested += OnExpandRequested;
        _viewModel.ToggleExpandRequested += OnToggleExpandRequested;
        _themeManager.ThemeChanged += OnThemeChanged;
    }

    /// <summary>Opens or activates the expanded window on the requested page.</summary>
    public void Show(ExpandedPage page)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.BeginInvokeSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            _viewModel.SelectedPage = page;
            _viewModel.AcknowledgeErrors();

            if (_window is null)
            {
                _window = new ExpandedWindow { DataContext = _viewModel };
                _themeManager.Register(_window);
                _window.SetRevitOwner(_viewModel.HostInfo.MainWindowHandle);
                _window.RestoreGeometry(_viewModel.Preferences);
                _window.ApplyTitleBar(_themeManager.CurrentTheme);
                _window.Closing += OnWindowClosing;
                _window.Show();
                _viewModel.SaveWindowGeometry(_window.Left, _window.Top, _window.Width, _window.Height, isExpanded: true);
            }
            else
            {
                if (_window.WindowState == WindowState.Minimized)
                {
                    _window.WindowState = WindowState.Normal;
                }

                _window.Activate();
            }
        });
    }

    /// <summary>Closes the expanded window if open, returning to compact mode.</summary>
    public void Close()
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.BeginInvokeSafe(() => _window?.Close());
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _viewModel.ExpandRequested -= OnExpandRequested;
        _viewModel.ToggleExpandRequested -= OnToggleExpandRequested;
        _themeManager.ThemeChanged -= OnThemeChanged;

        if (_window is not null)
        {
            _window.Closing -= OnWindowClosing;
            _window.Close();
            _window = null;
        }
    }

    private void OnThemeChanged(object? sender, BimproxyTheme theme) => _window?.ApplyTitleBar(theme);

    private void OnExpandRequested(object? sender, ExpandedPage page) => Show(page);

    private void OnToggleExpandRequested(object? sender, EventArgs e)
    {
        if (_window is not null && _window.IsVisible)
        {
            Close();
        }
        else
        {
            Show(_viewModel.SelectedPage);
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_window is not null)
        {
            Rect bounds = _window.WindowState == WindowState.Normal
                ? new Rect(_window.Left, _window.Top, _window.Width, _window.Height)
                : _window.RestoreBounds;
            _viewModel.SaveWindowGeometry(bounds.Left, bounds.Top, bounds.Width, bounds.Height, isExpanded: false);
            _window.Closing -= OnWindowClosing;
            _window = null;
        }
    }
}
