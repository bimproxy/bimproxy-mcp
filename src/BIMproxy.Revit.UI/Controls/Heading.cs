// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows;
using System.Windows.Automation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Marks a text as a heading for screen readers (page title = 1, group title = 2), so a user can jump from heading to
/// heading. One attached property for every Revit version: the WPF property behind it is missing from the reference
/// assemblies of the oldest one, where it is looked up at run time.
/// </summary>
public static class Heading
{
    /// <summary>Heading level: 0 (not a heading) or 1 to 9.</summary>
    public static readonly DependencyProperty LevelProperty = DependencyProperty.RegisterAttached(
        "Level",
        typeof(int),
        typeof(Heading),
        new PropertyMetadata(0, OnLevelChanged));

    /// <summary>Gets the heading level of an element.</summary>
    /// <param name="element">Element.</param>
    public static int GetLevel(DependencyObject element) =>
        (int)(element ?? throw new ArgumentNullException(nameof(element))).GetValue(LevelProperty);

    /// <summary>Sets the heading level of an element.</summary>
    /// <param name="element">Element.</param>
    /// <param name="value">0 (not a heading) or 1 to 9.</param>
    public static void SetLevel(DependencyObject element, int value) =>
        (element ?? throw new ArgumentNullException(nameof(element))).SetValue(LevelProperty, value);

    private static void OnLevelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        int level = Math.Max(0, Math.Min(9, (int)e.NewValue));
#if NETFRAMEWORK
        if (FrameworkHeadingLevel.Value is { } property)
        {
            d.SetValue(property, Enum.ToObject(property.PropertyType, level));
        }
#else
        AutomationProperties.SetHeadingLevel(d, (AutomationHeadingLevel)level);
#endif
    }

#if NETFRAMEWORK
    // Present in the .NET Framework 4.8 runtime; absent from its reference assemblies. Absent at run time: no heading.
    private static readonly Lazy<DependencyProperty?> FrameworkHeadingLevel = new(() =>
        typeof(AutomationProperties).GetField("HeadingLevelProperty")?.GetValue(null) as DependencyProperty);
#endif
}
