// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.UI;
using BIMproxy.Revit.UI.Themes;

namespace BIMproxy.Revit.UI;

/// <summary>Provides the WPF content of the BIMproxy dockable pane.</summary>
public sealed class BimproxyPaneProvider : IDockablePaneProvider
{
    private readonly PanelViewModel _viewModel;
    private readonly ThemeManager _themeManager;

    /// <summary>Initializes a new instance.</summary>
    public BimproxyPaneProvider(PanelViewModel viewModel, ThemeManager themeManager)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
    }

    /// <inheritdoc />
    public void SetupDockablePane(DockablePaneProviderData data)
    {
        if (data is null)
        {
            throw new ArgumentNullException(nameof(data));
        }

        var panel = new BimproxyPanel { DataContext = _viewModel };
        _themeManager.Register(panel);

        data.FrameworkElement = panel;
        data.VisibleByDefault = false;
        data.InitialState = new DockablePaneState { DockPosition = DockPosition.Right };
    }
}
