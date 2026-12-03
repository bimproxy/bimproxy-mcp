// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Renders a vector stroke icon from <c>Themes/Icons.xaml</c> tinted with a semantic <see cref="UiTone"/>
/// brush from the active theme dictionary (updates live on theme switch).
/// </summary>
public sealed class VectorIcon : Viewbox
{
    /// <summary>Identifies the <see cref="IconKey"/> dependency property.</summary>
    public static readonly DependencyProperty IconKeyProperty = DependencyProperty.Register(
        nameof(IconKey),
        typeof(string),
        typeof(VectorIcon),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>Identifies the <see cref="Tone"/> dependency property.</summary>
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone),
        typeof(UiTone),
        typeof(VectorIcon),
        new PropertyMetadata(UiTone.Neutral, OnVisualPropertyChanged));

    /// <summary>Identifies the <see cref="UsePrimaryTextBrush"/> dependency property.</summary>
    public static readonly DependencyProperty UsePrimaryTextBrushProperty = DependencyProperty.Register(
        nameof(UsePrimaryTextBrush),
        typeof(bool),
        typeof(VectorIcon),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    /// <summary>Identifies the <see cref="IsFilled"/> dependency property.</summary>
    public static readonly DependencyProperty IsFilledProperty = DependencyProperty.Register(
        nameof(IsFilled),
        typeof(bool),
        typeof(VectorIcon),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    private readonly Path _path;

    /// <summary>Initializes a new instance.</summary>
    public VectorIcon()
    {
        Stretch = Stretch.Uniform;
        IsHitTestVisible = false;
        _path = new Path
        {
            Width = 20,
            Height = 20,
            Stretch = Stretch.None,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
        _path.SetResourceReference(Shape.StrokeThicknessProperty, "Bn.Size.Stroke");
        Child = _path;
        Loaded += (_, _) => RefreshVisual();
    }

    /// <summary>Gets or sets the geometry resource key (e.g. <c>Icon.Check</c>).</summary>
    public string? IconKey
    {
        get => (string?)GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    /// <summary>Gets or sets the semantic tone mapped to a theme brush.</summary>
    public UiTone Tone
    {
        get => (UiTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the geometry is a filled shape (the BIMproxy mark) instead of a stroke.</summary>
    public bool IsFilled
    {
        get => (bool)GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether to tint with <c>Bn.Text</c> instead of <see cref="Tone"/>.</summary>
    public bool UsePrimaryTextBrush
    {
        get => (bool)GetValue(UsePrimaryTextBrushProperty);
        set => SetValue(UsePrimaryTextBrushProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VectorIcon icon)
        {
            icon.RefreshVisual();
        }
    }

    private void RefreshVisual()
    {
        if (!string.IsNullOrEmpty(IconKey))
        {
            _path.SetResourceReference(Path.DataProperty, IconKey);
        }
        else
        {
            _path.ClearValue(Path.DataProperty);
        }

        string brushKey = UsePrimaryTextBrush ? "Bn.Text" : ThemeBrushLookup.ResourceKey(Tone);
        if (IsFilled)
        {
            // A filled mark: no stroke, the geometry bounds are stretched to the icon box (crops the empty margin).
            _path.Stretch = Stretch.Uniform;
            _path.ClearValue(Shape.StrokeProperty);
            _path.StrokeThickness = 0;
            _path.SetResourceReference(Shape.FillProperty, brushKey);
        }
        else
        {
            _path.Stretch = Stretch.None;
            _path.ClearValue(Shape.FillProperty);
            _path.SetResourceReference(Shape.StrokeThicknessProperty, "Bn.Size.Stroke");
            _path.SetResourceReference(Shape.StrokeProperty, brushKey);
        }
    }
}
