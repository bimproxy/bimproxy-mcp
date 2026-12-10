// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Thin progress bar of the current AI action: fills from 0 to 1 when the progress is known, otherwise a short
/// segment slides along the track. With reduced motion the segment stays still. No spinner.
/// </summary>
public sealed class ActivityBar : Grid
{
    /// <summary>Identifies the <see cref="Value"/> dependency property: 0..1, or a negative value when unknown.</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(ActivityBar), new PropertyMetadata(-1.0, OnChanged));

    /// <summary>Identifies the <see cref="IsActive"/> dependency property.</summary>
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(ActivityBar), new PropertyMetadata(false, OnChanged));

    /// <summary>Identifies the <see cref="IsReducedMotion"/> dependency property.</summary>
    public static readonly DependencyProperty IsReducedMotionProperty = DependencyProperty.Register(
        nameof(IsReducedMotion), typeof(bool), typeof(ActivityBar), new PropertyMetadata(false, OnChanged));

    private const double SegmentRatio = 0.3;
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(1200));

    private readonly Border _indicator;
    private readonly TranslateTransform _slide = new();

    /// <summary>Initializes a new instance.</summary>
    public ActivityBar()
    {
        ClipToBounds = true;
        SetResourceReference(HeightProperty, "Bn.Size.ProgressHeight");
        var track = new Border();
        track.SetResourceReference(Border.BackgroundProperty, "Bn.Track");
        track.SetResourceReference(Border.CornerRadiusProperty, "Bn.Radius.Bar");
        _indicator = new Border { HorizontalAlignment = HorizontalAlignment.Left, RenderTransform = _slide };
        _indicator.SetResourceReference(Border.BackgroundProperty, "Bn.Accent");
        _indicator.SetResourceReference(Border.CornerRadiusProperty, "Bn.Radius.Bar");
        _ = Children.Add(track);
        _ = Children.Add(_indicator);
        SizeChanged += (_, _) => Update();
        IsVisibleChanged += (_, _) => Update();
    }

    /// <summary>Gets or sets the progress, 0..1, or a negative value when unknown.</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether an action is running (the bar moves only then).</summary>
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether Windows animations are turned off.</summary>
    public bool IsReducedMotion
    {
        get => (bool)GetValue(IsReducedMotionProperty);
        set => SetValue(IsReducedMotionProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((ActivityBar)d).Update();

    private void Update()
    {
        _slide.BeginAnimation(TranslateTransform.XProperty, null);
        _slide.X = 0;
        double width = ActualWidth;
        if (width <= 0)
        {
            return;
        }

        if (Value >= 0)
        {
            _indicator.Width = width * Math.Min(1, Value);
            return;
        }

        _indicator.Width = width * SegmentRatio;
        if (IsActive && IsVisible && !IsReducedMotion)
        {
            var slide = new DoubleAnimation(-_indicator.Width, width, SlideDuration) { RepeatBehavior = RepeatBehavior.Forever };
            _slide.BeginAnimation(TranslateTransform.XProperty, slide);
        }
    }
}
