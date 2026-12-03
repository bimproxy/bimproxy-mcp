// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>Inverted single-line toast strip at the bottom of the panel (auto-hides after 4 s; never used for errors).</summary>
public partial class Toast : UserControl
{
    /// <summary>Identifies the <see cref="Message"/> dependency property.</summary>
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(
        nameof(Message), typeof(string), typeof(Toast), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="ActionLabel"/> dependency property.</summary>
    public static readonly DependencyProperty ActionLabelProperty = DependencyProperty.Register(
        nameof(ActionLabel), typeof(string), typeof(Toast), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="ActionCommand"/> dependency property.</summary>
    public static readonly DependencyProperty ActionCommandProperty = DependencyProperty.Register(
        nameof(ActionCommand), typeof(ICommand), typeof(Toast), new PropertyMetadata(null));

    /// <summary>Initializes a new instance.</summary>
    public Toast()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }

    /// <summary>Gets or sets the toast message.</summary>
    public string Message
    {
        get => (string)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    /// <summary>Gets or sets the optional action link label.</summary>
    public string ActionLabel
    {
        get => (string)GetValue(ActionLabelProperty);
        set => SetValue(ActionLabelProperty, value);
    }

    /// <summary>Gets or sets the optional action link command.</summary>
    public ICommand? ActionCommand
    {
        get => (ICommand?)GetValue(ActionCommandProperty);
        set => SetValue(ActionCommandProperty, value);
    }
}
