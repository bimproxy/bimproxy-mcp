// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Controls;

namespace BIMproxy.Revit.UI.Views;

/// <summary>
/// Status page of the BIMproxy window: what needs the user, the action in progress, the connection, the
/// protections in force, the last actions and the versions.
/// </summary>
public partial class StatusPage : UserControl
{
    /// <summary>Initializes a new instance.</summary>
    public StatusPage()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }
}
