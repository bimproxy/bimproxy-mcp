// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// "Now" card showing the active AI call: spinning ring (static under reduced motion), state label, target,
/// elapsed time, and optional determinate progress bar ("n / total") (docs/contributing/ui-design.md §3).
/// </summary>
public partial class CurrentActionCard : UserControl
{
    /// <summary>Identifies the <see cref="StateLabel"/> dependency property.</summary>
    public static readonly DependencyProperty StateLabelProperty = DependencyProperty.Register(
        nameof(StateLabel), typeof(string), typeof(CurrentActionCard), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="TargetLabel"/> dependency property.</summary>
    public static readonly DependencyProperty TargetLabelProperty = DependencyProperty.Register(
        nameof(TargetLabel), typeof(string), typeof(CurrentActionCard), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="ElapsedLabel"/> dependency property.</summary>
    public static readonly DependencyProperty ElapsedLabelProperty = DependencyProperty.Register(
        nameof(ElapsedLabel), typeof(string), typeof(CurrentActionCard), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="IconKey"/> dependency property.</summary>
    public static readonly DependencyProperty IconKeyProperty = DependencyProperty.Register(
        nameof(IconKey), typeof(string), typeof(CurrentActionCard), new PropertyMetadata("Icon.Lines"));

    /// <summary>Identifies the <see cref="Tone"/> dependency property.</summary>
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(UiTone), typeof(CurrentActionCard), new PropertyMetadata(UiTone.Accent));

    /// <summary>Identifies the <see cref="HasProgress"/> dependency property.</summary>
    public static readonly DependencyProperty HasProgressProperty = DependencyProperty.Register(
        nameof(HasProgress), typeof(bool), typeof(CurrentActionCard), new PropertyMetadata(false, OnProgressChanged));

    /// <summary>Identifies the <see cref="ProgressCurrent"/> dependency property.</summary>
    public static readonly DependencyProperty ProgressCurrentProperty = DependencyProperty.Register(
        nameof(ProgressCurrent), typeof(double), typeof(CurrentActionCard), new PropertyMetadata(0.0, OnProgressChanged));

    /// <summary>Identifies the <see cref="ProgressTotal"/> dependency property.</summary>
    public static readonly DependencyProperty ProgressTotalProperty = DependencyProperty.Register(
        nameof(ProgressTotal), typeof(double), typeof(CurrentActionCard), new PropertyMetadata(100.0, OnProgressChanged));

    /// <summary>Identifies the <see cref="ProgressLabel"/> dependency property.</summary>
    public static readonly DependencyProperty ProgressLabelProperty = DependencyProperty.Register(
        nameof(ProgressLabel), typeof(string), typeof(CurrentActionCard), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="IsReducedMotion"/> dependency property.</summary>
    public static readonly DependencyProperty IsReducedMotionProperty = DependencyProperty.Register(
        nameof(IsReducedMotion), typeof(bool), typeof(CurrentActionCard), new PropertyMetadata(false));

    /// <summary>Identifies the <see cref="CanCancel"/> dependency property.</summary>
    public static readonly DependencyProperty CanCancelProperty = DependencyProperty.Register(
        nameof(CanCancel), typeof(bool), typeof(CurrentActionCard), new PropertyMetadata(false));

    /// <summary>Identifies the <see cref="CancelCommand"/> dependency property.</summary>
    public static readonly DependencyProperty CancelCommandProperty = DependencyProperty.Register(
        nameof(CancelCommand), typeof(ICommand), typeof(CurrentActionCard), new PropertyMetadata(null));

    /// <summary>Identifies the <see cref="CancelLabel"/> dependency property.</summary>
    public static readonly DependencyProperty CancelLabelProperty = DependencyProperty.Register(
        nameof(CancelLabel), typeof(string), typeof(CurrentActionCard), new PropertyMetadata("Cancel"));

    /// <summary>Identifies the <see cref="CancelAutomationName"/> dependency property.</summary>
    public static readonly DependencyProperty CancelAutomationNameProperty = DependencyProperty.Register(
        nameof(CancelAutomationName), typeof(string), typeof(CurrentActionCard), new PropertyMetadata("Cancel current write action"));

    /// <summary>Initializes a new instance.</summary>
    public CurrentActionCard()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
        UpdateBar();
    }

    /// <summary>Gets or sets the active state label (e.g. "Reading the model").</summary>
    public string StateLabel
    {
        get => (string)GetValue(StateLabelProperty);
        set => SetValue(StateLabelProperty, value);
    }

    /// <summary>Gets or sets the tool or short target label.</summary>
    public string TargetLabel
    {
        get => (string)GetValue(TargetLabelProperty);
        set => SetValue(TargetLabelProperty, value);
    }

    /// <summary>Gets or sets the formatted elapsed time.</summary>
    public string ElapsedLabel
    {
        get => (string)GetValue(ElapsedLabelProperty);
        set => SetValue(ElapsedLabelProperty, value);
    }

    /// <summary>Gets or sets the icon key shown when reduced motion is active.</summary>
    public string IconKey
    {
        get => (string)GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    /// <summary>Gets or sets the semantic tone.</summary>
    public UiTone Tone
    {
        get => (UiTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    /// <summary>Gets or sets whether a determinate progress bar is shown.</summary>
    public bool HasProgress
    {
        get => (bool)GetValue(HasProgressProperty);
        set => SetValue(HasProgressProperty, value);
    }

    /// <summary>Gets or sets the current progress value.</summary>
    public double ProgressCurrent
    {
        get => (double)GetValue(ProgressCurrentProperty);
        set => SetValue(ProgressCurrentProperty, value);
    }

    /// <summary>Gets or sets the total progress value.</summary>
    public double ProgressTotal
    {
        get => (double)GetValue(ProgressTotalProperty);
        set => SetValue(ProgressTotalProperty, value);
    }

    /// <summary>Gets or sets the formatted "n / total" label.</summary>
    public string ProgressLabel
    {
        get => (string)GetValue(ProgressLabelProperty);
        set => SetValue(ProgressLabelProperty, value);
    }

    /// <summary>Gets or sets whether reduced motion is enabled (replaces spin with static icon).</summary>
    public bool IsReducedMotion
    {
        get => (bool)GetValue(IsReducedMotionProperty);
        set => SetValue(IsReducedMotionProperty, value);
    }

    /// <summary>Gets or sets whether the Cancel button is visible for the active write action.</summary>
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

    private static void OnProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CurrentActionCard card)
        {
            card.UpdateBar();
        }
    }

    private void UpdateBar() =>
        WorkBar.Value = HasProgress && ProgressTotal > 0 ? ProgressCurrent / ProgressTotal : -1;
}
