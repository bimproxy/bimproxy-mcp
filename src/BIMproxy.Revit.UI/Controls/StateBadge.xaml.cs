// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>Displays one of the 12 unified states as icon + label + semantic colour (docs/contributing/ui-design.md §3).</summary>
public partial class StateBadge : UserControl
{
    /// <summary>Identifies the <see cref="IconKey"/> dependency property.</summary>
    public static readonly DependencyProperty IconKeyProperty = DependencyProperty.Register(
        nameof(IconKey), typeof(string), typeof(StateBadge), new PropertyMetadata("Icon.Circle"));

    /// <summary>Identifies the <see cref="Label"/> dependency property.</summary>
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(StateBadge), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Tone"/> dependency property.</summary>
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(UiTone), typeof(StateBadge), new PropertyMetadata(UiTone.Ok, OnToneChanged));

    /// <summary>Initializes a new instance.</summary>
    public StateBadge()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
        ApplyToneBrush();
    }

    /// <summary>Gets or sets the vector icon key.</summary>
    public string IconKey
    {
        get => (string)GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    /// <summary>Gets or sets the state label.</summary>
    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>Gets or sets the semantic tone.</summary>
    public UiTone Tone
    {
        get => (UiTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    private static void OnToneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StateBadge badge)
        {
            badge.ApplyToneBrush();
        }
    }

    private void ApplyToneBrush() =>
        LabelText.SetResourceReference(TextBlock.ForegroundProperty, ThemeBrushLookup.ResourceKey(Tone));
}
