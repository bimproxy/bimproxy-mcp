// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Controls;

namespace BIMproxy.Revit.UI.Views;

/// <summary>
/// The "Privacy" section of the Settings page: the level selector (ADR 0016); its rules are in
/// PrivacyLevelChoice.
/// </summary>
public partial class PrivacySettingsSection : UserControl
{
    /// <summary>Initializes a new instance.</summary>
    public PrivacySettingsSection()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }
}
