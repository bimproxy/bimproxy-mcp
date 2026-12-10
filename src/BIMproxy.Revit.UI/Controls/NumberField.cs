// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Attached behaviour of the number fields (<c>Bn.NumberInput</c>): Up and Down change the value by 1, Page Up and Page
/// Down by 10; <see cref="IsInvalidProperty"/> draws the field in the error colour.
/// </summary>
public static class NumberField
{
    /// <summary>Identifies the StepWithArrows attached property.</summary>
    public static readonly DependencyProperty StepWithArrowsProperty = DependencyProperty.RegisterAttached(
        "StepWithArrows", typeof(bool), typeof(NumberField), new PropertyMetadata(false, OnStepWithArrowsChanged));

    /// <summary>Identifies the IsInvalid attached property.</summary>
    public static readonly DependencyProperty IsInvalidProperty = DependencyProperty.RegisterAttached(
        "IsInvalid", typeof(bool), typeof(NumberField), new PropertyMetadata(false));

    /// <summary>Gets whether the arrow and page keys step the value of the field.</summary>
    /// <param name="element">The text box.</param>
    public static bool GetStepWithArrows(DependencyObject element) =>
        element is not null && (bool)element.GetValue(StepWithArrowsProperty);

    /// <summary>Sets whether the arrow and page keys step the value of the field.</summary>
    /// <param name="element">The text box.</param>
    /// <param name="value">True to step.</param>
    public static void SetStepWithArrows(DependencyObject element, bool value) =>
        element?.SetValue(StepWithArrowsProperty, value);

    /// <summary>Gets whether the field holds a value the page refuses.</summary>
    /// <param name="element">The text box.</param>
    public static bool GetIsInvalid(DependencyObject element) =>
        element is not null && (bool)element.GetValue(IsInvalidProperty);

    /// <summary>Sets whether the field holds a value the page refuses.</summary>
    /// <param name="element">The text box.</param>
    /// <param name="value">True when refused.</param>
    public static void SetIsInvalid(DependencyObject element, bool value) =>
        element?.SetValue(IsInvalidProperty, value);

    private static void OnStepWithArrowsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box)
        {
            return;
        }

        box.PreviewKeyDown -= OnPreviewKeyDown;
        if ((bool)e.NewValue)
        {
            box.PreviewKeyDown += OnPreviewKeyDown;
        }
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.IsReadOnly)
        {
            return;
        }

        int delta = e.Key switch
        {
            Key.Up => NumberStep.Small,
            Key.Down => -NumberStep.Small,
            Key.PageUp => NumberStep.Large,
            Key.PageDown => -NumberStep.Large,
            _ => 0,
        };
        if (delta == 0)
        {
            return;
        }

        string? next = NumberStep.Apply(box.Text, delta);
        if (next is not null)
        {
            // SetCurrentValue keeps the binding of the field: the view model receives the new text.
            box.SetCurrentValue(TextBox.TextProperty, next);
            box.CaretIndex = next.Length;
        }

        e.Handled = true;
    }
}
