// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Controls;

namespace BIMproxy.Revit.UI.Views;

/// <summary>Reports page of the BIMproxy window: the reports the AI left at the end of its tasks, with links to the elements.</summary>
public partial class ReportsPage : UserControl
{
    /// <summary>Initializes a new instance.</summary>
    public ReportsPage()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }
}
