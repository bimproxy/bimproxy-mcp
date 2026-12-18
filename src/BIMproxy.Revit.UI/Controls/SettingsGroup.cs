// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// A titled group of rows: a small title, one card that holds the rows, and an optional explanation under the
/// card (docs/contributing/ui-design.md §3). The look comes from the implicit style in <c>Themes/Controls.xaml</c>.
/// </summary>
public sealed class SettingsGroup : ContentControl
{
    /// <summary>Identifies the <see cref="Header"/> dependency property.</summary>
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(string), typeof(SettingsGroup), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Footer"/> dependency property.</summary>
    public static readonly DependencyProperty FooterProperty = DependencyProperty.Register(
        nameof(Footer), typeof(string), typeof(SettingsGroup), new PropertyMetadata(string.Empty));

    /// <summary>Initializes a new instance.</summary>
    public SettingsGroup()
    {
        Focusable = false;
        IsTabStop = false;
    }

    /// <summary>Gets or sets the title shown above the card; empty hides it.</summary>
    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>Gets or sets the explanation shown under the card; empty hides it.</summary>
    public string Footer
    {
        get => (string)GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }
}
