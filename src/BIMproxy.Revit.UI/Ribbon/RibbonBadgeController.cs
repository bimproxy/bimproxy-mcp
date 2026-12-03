// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows.Threading;
using Autodesk.Revit.UI;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Themes;

namespace BIMproxy.Revit.UI.Ribbon;

/// <summary>
/// Updates the Revit ribbon button's badged <see cref="System.Windows.Media.DrawingImage"/> and tooltip
/// on Revit's UI thread, throttled to at most once every 250 ms.
/// </summary>
public sealed class RibbonBadgeController : IDisposable
{
    private static readonly TimeSpan MinUpdateInterval = TimeSpan.FromMilliseconds(250);

    private readonly PushButton _button;
    private readonly PanelViewModel _viewModel;
    private readonly ThemeManager _themeManager;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _throttleTimer;

    private RibbonBadgeKind? _renderedBadge;
    private BimproxyTheme? _renderedTheme;
    private string? _renderedTooltip;
    private DateTimeOffset _lastUpdateUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    /// <summary>Initializes a new instance and renders the initial ribbon button image.</summary>
    /// <param name="button">The Revit ribbon push button.</param>
    /// <param name="viewModel">BIMproxy panel view model.</param>
    /// <param name="themeManager">Theme manager.</param>
    /// <param name="dispatcher">UI dispatcher (Revit main thread).</param>
    public RibbonBadgeController(
        PushButton button,
        PanelViewModel viewModel,
        ThemeManager themeManager,
        Dispatcher dispatcher)
    {
        _button = button ?? throw new ArgumentNullException(nameof(button));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _throttleTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = MinUpdateInterval };
        _throttleTimer.Tick += (_, _) =>
        {
            _throttleTimer.Stop();
            UiDispatch.RunGuarded(ApplyNow);
        };

        _viewModel.RibbonStateChanged += OnStateOrThemeChanged;
        _themeManager.ThemeChanged += OnThemeChanged;

        ApplyNow();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _throttleTimer.Stop();
        _viewModel.RibbonStateChanged -= OnStateOrThemeChanged;
        _themeManager.ThemeChanged -= OnThemeChanged;
    }

    private void OnStateOrThemeChanged(object? sender, EventArgs e) => ScheduleUpdate();

    private void OnThemeChanged(object? sender, BimproxyTheme mode) => ScheduleUpdate();

    private void ScheduleUpdate()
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

            TimeSpan elapsed = DateTimeOffset.UtcNow - _lastUpdateUtc;
            if (elapsed >= MinUpdateInterval)
            {
                _throttleTimer.Stop();
                UiDispatch.RunGuarded(ApplyNow);
            }
            else if (!_throttleTimer.IsEnabled)
            {
                _throttleTimer.Interval = MinUpdateInterval - elapsed;
                _throttleTimer.Start();
            }
        });
    }

    private void ApplyNow()
    {
        if (_disposed)
        {
            return;
        }

        RibbonBadgeKind badge = _viewModel.RibbonBadgeKind;
        BimproxyTheme theme = _themeManager.CurrentTheme;
        string tooltip = _viewModel.RibbonTooltip;

        if (_renderedBadge != badge || _renderedTheme != theme)
        {
            _button.LargeImage = RibbonIconRenderer.Render(badge, theme, RibbonIconRenderer.LargeSize);
            _button.Image = RibbonIconRenderer.Render(badge, theme, RibbonIconRenderer.SmallSize);
            _renderedBadge = badge;
            _renderedTheme = theme;
        }

        if (!string.Equals(_renderedTooltip, tooltip, StringComparison.Ordinal))
        {
            _button.ToolTip = tooltip;
            _renderedTooltip = tooltip;
        }

        _lastUpdateUtc = DateTimeOffset.UtcNow;
    }
}
