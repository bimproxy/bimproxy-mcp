// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>Converts a boolean to <see cref="Visibility.Visible"/> or <see cref="Visibility.Collapsed"/> (with optional inversion).</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    /// <summary>Gets or sets a value indicating whether to invert the boolean.</summary>
    public bool Invert { get; set; }

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Converts a non-empty string to <see cref="Visibility.Visible"/> and empty/null to <see cref="Visibility.Collapsed"/>.</summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Converts a non-null object to <see cref="Visibility.Visible"/> and null to <see cref="Visibility.Collapsed"/> (optional inversion).</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    /// <summary>Gets or sets a value indicating whether to show when null instead of non-null.</summary>
    public bool Invert { get; set; }

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool present = value is not null;
        if (Invert)
        {
            present = !present;
        }

        return present ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Resolves a <see cref="UiTone"/> to a theme <see cref="Brush"/> from the target element's resources.</summary>
public static class ThemeBrushLookup
{
    /// <summary>Gets the theme resource key for a <see cref="UiTone"/>.</summary>
    /// <param name="tone">The tone.</param>
    /// <returns>The resource key (e.g. <c>Bn.Accent</c>).</returns>
    public static string ResourceKey(UiTone tone) => tone switch
    {
        UiTone.Ok => "Bn.Ok",
        UiTone.Accent => "Bn.Accent",
        UiTone.Warn => "Bn.Warn",
        UiTone.Err => "Bn.Err",
        _ => "Bn.Text3",
    };

    /// <summary>Resolves a <see cref="UiTone"/> to a <see cref="Brush"/> on <paramref name="element"/>.</summary>
    /// <param name="element">Element whose resource tree holds the active theme dictionary.</param>
    /// <param name="tone">The tone.</param>
    /// <returns>The resolved brush, or null if not found.</returns>
    public static Brush? ResolveBrush(FrameworkElement element, UiTone tone) =>
        element?.TryFindResource(ResourceKey(tone)) as Brush;

    /// <summary>Resolves a <see cref="Geometry"/> icon key on <paramref name="element"/>.</summary>
    /// <param name="element">Element whose resource tree holds <c>Icons.xaml</c>.</param>
    /// <param name="iconKey">The icon key (e.g. <c>Icon.Check</c>).</param>
    /// <returns>The resolved geometry, or null if not found.</returns>
    public static Geometry? ResolveGeometry(FrameworkElement element, string? iconKey) =>
        !string.IsNullOrEmpty(iconKey) ? element?.TryFindResource(iconKey) as Geometry : null;
}
