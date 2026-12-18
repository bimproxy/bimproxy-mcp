// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BIMproxy.Revit.UI.Controls;

namespace BIMproxy.Revit.UI.Tests;

/// <summary>Lays a WPF element out off screen, lists the controls whose rectangles overlap, and can save a picture.</summary>
internal static class LayoutProbe
{
    private const double Tolerance = 1.0;

    /// <summary>Environment variable: when set to a folder, every rendered page is saved there as a PNG.</summary>
    public const string ShotsFolderVariable = "BIMPROXY_UI_SHOTS";

    /// <summary>Measures and arranges <paramref name="root"/> at the given size.</summary>
    public static void Layout(FrameworkElement root, double width, double height)
    {
        root.Width = width;
        root.Height = height;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    /// <summary>Finds every visible control under <paramref name="scope"/> that overlaps another one (neither contains the other).</summary>
    public static IReadOnlyList<string> FindOverlaps(FrameworkElement scope, FrameworkElement coordinateRoot)
    {
        List<(FrameworkElement Element, Rect Bounds)> items = Collect(scope)
            .Select(e => (Element: e, Bounds: BoundsOf(e, coordinateRoot)))
            .Where(i => i.Bounds.Width > 0 && i.Bounds.Height > 0)
            .ToList();

        var overlaps = new List<string>();
        for (int a = 0; a < items.Count; a++)
        {
            for (int b = a + 1; b < items.Count; b++)
            {
                if (IsAncestorOrSelf(items[a].Element, items[b].Element) || IsAncestorOrSelf(items[b].Element, items[a].Element))
                {
                    continue;
                }

                Rect first = items[a].Bounds;
                Rect second = items[b].Bounds;
                double overlapWidth = Math.Min(first.Right, second.Right) - Math.Max(first.Left, second.Left);
                double overlapHeight = Math.Min(first.Bottom, second.Bottom) - Math.Max(first.Top, second.Top);
                if (overlapWidth <= Tolerance || overlapHeight <= Tolerance)
                {
                    continue;
                }

                if (Contains(first, second) || Contains(second, first))
                {
                    continue;
                }

                overlaps.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{Describe(items[a].Element)} {Format(first)}  x  {Describe(items[b].Element)} {Format(second)}  (overlap {overlapWidth:0.#} x {overlapHeight:0.#})"));
            }
        }

        return overlaps;
    }

    /// <summary>Bounds, relative to <paramref name="root"/>, of the card of every visible settings group under <paramref name="scope"/>.</summary>
    public static IEnumerable<Rect> GroupCardBounds(DependencyObject scope, FrameworkElement root)
    {
        int count = VisualTreeHelper.GetChildrenCount(scope);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(scope, i);
            if (child is UIElement { Visibility: not Visibility.Visible })
            {
                continue;
            }

            if (child is Border { TemplatedParent: SettingsGroup } element)
            {
                yield return BoundsOf(element, root);
            }

            foreach (Rect inner in GroupCardBounds(child, root))
            {
                yield return inner;
            }
        }
    }

    /// <summary>Renders <paramref name="root"/> to a PNG file.</summary>
    public static void SavePng(FrameworkElement root, string file)
    {
        string? folder = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(folder))
        {
            _ = Directory.CreateDirectory(folder);
        }

        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(file, FileMode.Create, FileAccess.Write);
        encoder.Save(stream);
    }

    private static IEnumerable<FrameworkElement> Collect(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement { Visibility: not Visibility.Visible })
            {
                continue;
            }

            if (child is FrameworkElement element && IsChecked(element))
            {
                yield return element;
            }

            foreach (FrameworkElement inner in Collect(child))
            {
                yield return inner;
            }
        }
    }

    private static bool IsChecked(FrameworkElement element) =>
        element is TextBlock or ButtonBase or TextBox or ComboBox or VectorIcon
        || (element is Border border && border.Child is not null && border.ActualHeight > 2);

    private static Rect BoundsOf(FrameworkElement element, FrameworkElement root)
    {
        Point origin = element.TransformToAncestor(root).Transform(new Point(0, 0));
        return new Rect(origin, new Size(element.ActualWidth, element.ActualHeight));
    }

    private static bool IsAncestorOrSelf(DependencyObject ancestor, DependencyObject node)
    {
        DependencyObject? current = node;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool Contains(Rect outer, Rect inner) =>
        outer.Left <= inner.Left + Tolerance && outer.Top <= inner.Top + Tolerance
        && outer.Right >= inner.Right - Tolerance && outer.Bottom >= inner.Bottom - Tolerance;

    private static string Describe(FrameworkElement element)
    {
        string text = element switch
        {
            TextBlock block => block.Text,
            ContentControl content when content.Content is string s => s,
            TextBox box => box.Text,
            _ => string.Empty,
        };
        if (text.Length > 40)
        {
            text = text[..40] + "...";
        }

        string name = string.IsNullOrEmpty(element.Name) ? string.Empty : "#" + element.Name;
        return $"{element.GetType().Name}{name}\"{text}\"";
    }

    private static string Format(Rect r) =>
        string.Create(CultureInfo.InvariantCulture, $"[{r.Left:0},{r.Top:0} {r.Width:0}x{r.Height:0}]");
}
