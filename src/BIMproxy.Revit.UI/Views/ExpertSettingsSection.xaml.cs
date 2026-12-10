// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Controls;

namespace BIMproxy.Revit.UI.Views;

/// <summary>
/// The "Expert mode" section of the Settings page: scripts, what they may do, and how Revit dialogs are
/// answered (ADR 0027).
/// </summary>
public partial class ExpertSettingsSection : UserControl
{
    /// <summary>Initializes a new instance.</summary>
    public ExpertSettingsSection()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }
}
