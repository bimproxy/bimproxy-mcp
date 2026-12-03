// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using BIMproxy.Revit.UI.Controls;

namespace BIMproxy.Revit.UI.Overlay;

/// <summary>The menu flyout opened from the BIMproxy ribbon button (bound to <see cref="PanelViewModel"/>).</summary>
public partial class OverlayMenuView : UserControl
{
    private const string WebsiteUrl = "https://bimproxy.com";

    private PanelViewModel? _subscribed;

    /// <summary>Initializes a new instance.</summary>
    public OverlayMenuView()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Raised when the user used a row or the gear: the menu closes.</summary>
    public event EventHandler? ActionInvoked;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_subscribed is not null)
        {
            _subscribed.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _subscribed = e.NewValue as PanelViewModel;
        if (_subscribed is not null)
        {
            _subscribed.PropertyChanged += OnViewModelPropertyChanged;
        }

        ApplyDotBrush();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PanelViewModel.AccessStatusTone))
        {
            ApplyDotBrush();
        }
    }

    private void ApplyDotBrush()
    {
        if (_subscribed is not null)
        {
            StatusDot.SetResourceReference(Shape.FillProperty, ThemeBrushLookup.ResourceKey(_subscribed.AccessStatusTone));
        }
    }

    private void OnActionClick(object sender, RoutedEventArgs e) => ActionInvoked?.Invoke(this, EventArgs.Empty);

    // The only moment BIMproxy opens the network side of the machine: the user clicks the link, the default browser opens.
    private void OnWebsiteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _ = Process.Start(new ProcessStartInfo(WebsiteUrl) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // No default browser configured: nothing to open.
        }

        ActionInvoked?.Invoke(this, EventArgs.Empty);
    }
}
