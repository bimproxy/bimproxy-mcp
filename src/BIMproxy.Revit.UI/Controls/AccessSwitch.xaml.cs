// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Top card of the compact panel showing connection summary and the one-click AI access switch
/// (docs/contributing/ui-design.md §3, §8).
/// </summary>
public partial class AccessSwitch : UserControl
{
    /// <summary>Identifies the <see cref="Title"/> dependency property.</summary>
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(AccessSwitch), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Subtitle"/> dependency property.</summary>
    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(AccessSwitch), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="IsAccessEnabled"/> dependency property.</summary>
    public static readonly DependencyProperty IsAccessEnabledProperty = DependencyProperty.Register(
        nameof(IsAccessEnabled), typeof(bool), typeof(AccessSwitch), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>Identifies the <see cref="StatusTone"/> dependency property.</summary>
    public static readonly DependencyProperty StatusToneProperty = DependencyProperty.Register(
        nameof(StatusTone), typeof(UiTone), typeof(AccessSwitch), new PropertyMetadata(UiTone.Neutral, OnToneChanged));

    /// <summary>Identifies the <see cref="SwitchAutomationName"/> dependency property.</summary>
    public static readonly DependencyProperty SwitchAutomationNameProperty = DependencyProperty.Register(
        nameof(SwitchAutomationName), typeof(string), typeof(AccessSwitch), new PropertyMetadata("Toggle AI access"));

    /// <summary>Identifies the <see cref="IsWorking"/> dependency property.</summary>
    public static readonly DependencyProperty IsWorkingProperty = DependencyProperty.Register(
        nameof(IsWorking), typeof(bool), typeof(AccessSwitch), new PropertyMetadata(false, OnWorkingChanged));

    /// <summary>Identifies the <see cref="Progress"/> dependency property.</summary>
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(AccessSwitch), new PropertyMetadata(-1.0));

    /// <summary>Identifies the <see cref="IsReducedMotion"/> dependency property.</summary>
    public static readonly DependencyProperty IsReducedMotionProperty = DependencyProperty.Register(
        nameof(IsReducedMotion), typeof(bool), typeof(AccessSwitch), new PropertyMetadata(false));

    /// <summary>Identifies the <see cref="CanCancel"/> dependency property.</summary>
    public static readonly DependencyProperty CanCancelProperty = DependencyProperty.Register(
        nameof(CanCancel), typeof(bool), typeof(AccessSwitch), new PropertyMetadata(false, OnWorkingChanged));

    /// <summary>Identifies the <see cref="CancelCommand"/> dependency property.</summary>
    public static readonly DependencyProperty CancelCommandProperty = DependencyProperty.Register(
        nameof(CancelCommand), typeof(ICommand), typeof(AccessSwitch), new PropertyMetadata(null));

    /// <summary>Identifies the <see cref="CancelLabel"/> dependency property.</summary>
    public static readonly DependencyProperty CancelLabelProperty = DependencyProperty.Register(
        nameof(CancelLabel), typeof(string), typeof(AccessSwitch), new PropertyMetadata("Cancel"));

    /// <summary>Identifies the <see cref="CancelAutomationName"/> dependency property.</summary>
    public static readonly DependencyProperty CancelAutomationNameProperty = DependencyProperty.Register(
        nameof(CancelAutomationName), typeof(string), typeof(AccessSwitch), new PropertyMetadata("Cancel current write action"));

    /// <summary>Identifies the <see cref="ProgressLabel"/> dependency property.</summary>
    public static readonly DependencyProperty ProgressLabelProperty = DependencyProperty.Register(
        nameof(ProgressLabel), typeof(string), typeof(AccessSwitch), new PropertyMetadata(string.Empty));

    /// <summary>Initializes a new instance.</summary>
    public AccessSwitch()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
        ApplyDotBrush();
    }

    /// <summary>Gets or sets the card title ("AI access").</summary>
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>Gets or sets the connection/status subtitle.</summary>
    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    /// <summary>Gets or sets whether AI access is currently enabled.</summary>
    public bool IsAccessEnabled
    {
        get => (bool)GetValue(IsAccessEnabledProperty);
        set => SetValue(IsAccessEnabledProperty, value);
    }

    /// <summary>Gets or sets the semantic tone of the status indicator dot.</summary>
    public UiTone StatusTone
    {
        get => (UiTone)GetValue(StatusToneProperty);
        set => SetValue(StatusToneProperty, value);
    }

    /// <summary>Gets or sets the accessible name of the switch control.</summary>
    public string SwitchAutomationName
    {
        get => (string)GetValue(SwitchAutomationNameProperty);
        set => SetValue(SwitchAutomationNameProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the AI is working (shows the bar).</summary>
    public bool IsWorking
    {
        get => (bool)GetValue(IsWorkingProperty);
        set => SetValue(IsWorkingProperty, value);
    }

    /// <summary>Gets or sets the progress of the current action, 0..1, or a negative value when unknown.</summary>
    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether Windows animations are turned off.</summary>
    public bool IsReducedMotion
    {
        get => (bool)GetValue(IsReducedMotionProperty);
        set => SetValue(IsReducedMotionProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the active write action can be cancelled.</summary>
    public bool CanCancel
    {
        get => (bool)GetValue(CanCancelProperty);
        set => SetValue(CanCancelProperty, value);
    }

    /// <summary>Gets or sets the command invoked when the user clicks Cancel.</summary>
    public ICommand? CancelCommand
    {
        get => (ICommand?)GetValue(CancelCommandProperty);
        set => SetValue(CancelCommandProperty, value);
    }

    /// <summary>Gets or sets the localized text of the Cancel button.</summary>
    public string CancelLabel
    {
        get => (string)GetValue(CancelLabelProperty);
        set => SetValue(CancelLabelProperty, value);
    }

    /// <summary>Gets or sets the accessible name of the Cancel button.</summary>
    public string CancelAutomationName
    {
        get => (string)GetValue(CancelAutomationNameProperty);
        set => SetValue(CancelAutomationNameProperty, value);
    }

    /// <summary>Gets or sets the formatted progress label (e.g. "100 / 500").</summary>
    public string ProgressLabel
    {
        get => (string)GetValue(ProgressLabelProperty);
        set => SetValue(ProgressLabelProperty, value);
    }

    private static void OnWorkingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AccessSwitch card)
        {
            card.WorkBar.Visibility = card.IsWorking ? Visibility.Visible : Visibility.Hidden;
            card.CancelRow.Visibility = card.IsWorking && card.CanCancel ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void OnToneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AccessSwitch card)
        {
            card.ApplyDotBrush();
        }
    }

    private void ApplyDotBrush() =>
        StatusDot.SetResourceReference(Shape.FillProperty, ThemeBrushLookup.ResourceKey(StatusTone));
}
