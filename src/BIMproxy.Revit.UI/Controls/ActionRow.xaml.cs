// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Compact action row: status icon, plain-language label, one-line meta, and relative time (docs/contributing/ui-design.md
/// §3).
/// </summary>
public partial class ActionRow : UserControl
{
    /// <summary>Identifies the <see cref="IconKey"/> dependency property.</summary>
    public static readonly DependencyProperty IconKeyProperty = DependencyProperty.Register(
        nameof(IconKey), typeof(string), typeof(ActionRow), new PropertyMetadata("Icon.Check"));

    /// <summary>Identifies the <see cref="Tone"/> dependency property.</summary>
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(UiTone), typeof(ActionRow), new PropertyMetadata(UiTone.Ok));

    /// <summary>Identifies the <see cref="PrimaryText"/> dependency property.</summary>
    public static readonly DependencyProperty PrimaryTextProperty = DependencyProperty.Register(
        nameof(PrimaryText), typeof(string), typeof(ActionRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="SecondaryText"/> dependency property.</summary>
    public static readonly DependencyProperty SecondaryTextProperty = DependencyProperty.Register(
        nameof(SecondaryText), typeof(string), typeof(ActionRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="TimeText"/> dependency property.</summary>
    public static readonly DependencyProperty TimeTextProperty = DependencyProperty.Register(
        nameof(TimeText), typeof(string), typeof(ActionRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="AccessibleName"/> dependency property.</summary>
    public static readonly DependencyProperty AccessibleNameProperty = DependencyProperty.Register(
        nameof(AccessibleName), typeof(string), typeof(ActionRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Command"/> dependency property.</summary>
    public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(
        nameof(Command), typeof(ICommand), typeof(ActionRow), new PropertyMetadata(null));

    /// <summary>Identifies the <see cref="CommandParameter"/> dependency property.</summary>
    public static readonly DependencyProperty CommandParameterProperty = DependencyProperty.Register(
        nameof(CommandParameter), typeof(object), typeof(ActionRow), new PropertyMetadata(null));

    /// <summary>Initializes a new instance.</summary>
    public ActionRow()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }

    /// <summary>Gets or sets the status icon key.</summary>
    public string IconKey
    {
        get => (string)GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    /// <summary>Gets or sets the status tone.</summary>
    public UiTone Tone
    {
        get => (UiTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    /// <summary>Gets or sets the primary action text.</summary>
    public string PrimaryText
    {
        get => (string)GetValue(PrimaryTextProperty);
        set => SetValue(PrimaryTextProperty, value);
    }

    /// <summary>Gets or sets the secondary metadata line (duration or error code).</summary>
    public string SecondaryText
    {
        get => (string)GetValue(SecondaryTextProperty);
        set => SetValue(SecondaryTextProperty, value);
    }

    /// <summary>Gets or sets the right-aligned relative time text.</summary>
    public string TimeText
    {
        get => (string)GetValue(TimeTextProperty);
        set => SetValue(TimeTextProperty, value);
    }

    /// <summary>Gets or sets the accessible name announced to screen readers.</summary>
    public string AccessibleName
    {
        get => (string)GetValue(AccessibleNameProperty);
        set => SetValue(AccessibleNameProperty, value);
    }

    /// <summary>Gets or sets the command invoked when the row is clicked.</summary>
    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    /// <summary>Gets or sets the parameter passed to <see cref="Command"/>.</summary>
    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }
}
