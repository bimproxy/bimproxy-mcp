// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows;
using System.Windows.Media;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Themes;

namespace BIMproxy.Revit.UI.Ribbon;

/// <summary>
/// Renders the BIMproxy Revit ribbon button icon as a <see cref="DrawingImage"/> using active theme tokens,
/// with a 12 px state badge at the bottom right (docs/ui-design.md §4).
/// </summary>
public static class RibbonIconRenderer
{
    /// <summary>Standard large ribbon button size (32 × 32 DIP).</summary>
    public const int LargeSize = 32;

    /// <summary>Standard small ribbon button size (16 × 16 DIP).</summary>
    public const int SmallSize = 16;

    /// <summary>Share of the canvas taken by the mark (its longer side).</summary>
    private const double MarkBoxRatio = 0.875;

    /// <summary>Badge diameter at 32 × 32 DIP (docs/ui-design.md §4).</summary>
    public const double LargeBadgeDiameter = 12.0;

    /// <summary>Renders the BIMproxy mark and optional state badge as a frozen <see cref="DrawingImage"/>.</summary>
    /// <param name="badge">State badge kind.</param>
    /// <param name="theme">Active theme mode (supplies token colours).</param>
    /// <param name="size">Target size in DIPs (<see cref="LargeSize"/> or <see cref="SmallSize"/>).</param>
    /// <returns>A frozen vector <see cref="DrawingImage"/> ready for <c>PushButton.LargeImage</c> or <c>Image</c>.</returns>
    public static DrawingImage Render(RibbonBadgeKind badge, BimproxyTheme theme, int size)
    {
        ResourceDictionary resources = ThemeManager.CreateThemeResources(theme);
        Brush markBrush = (resources["Bn.Text"] as Brush) ?? Brushes.Black;
        Brush cutoutBrush = (resources["Bn.Bg"] as Brush) ?? Brushes.White;
        Geometry cubeGeometry = (resources["Icon.BimproxyMark"] as Geometry) ?? Geometry.Empty;

        var group = new DrawingGroup();

        // Transparent bounding box keeps the icon centered and prevents clipping.
        group.Children.Add(new GeometryDrawing(
            Brushes.Transparent,
            null,
            new RectangleGeometry(new Rect(0, 0, size, size))));

        // Padlock cube mark: a filled shape, cropped to its content and centered in a box of 7/8 of the canvas.
        Rect bounds = cubeGeometry.Bounds;
        if (!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0)
        {
            double box = size * MarkBoxRatio;
            double scale = Math.Min(box / bounds.Width, box / bounds.Height);
            double offsetX = ((size - (bounds.Width * scale)) / 2.0) - (bounds.X * scale);
            double offsetY = ((size - (bounds.Height * scale)) / 2.0) - (bounds.Y * scale);
            var markGroup = new DrawingGroup
            {
                Transform = new MatrixTransform(scale, 0, 0, scale, offsetX, offsetY),
            };
            markGroup.Children.Add(new GeometryDrawing(markBrush, null, cubeGeometry));
            group.Children.Add(markGroup);
        }

        if (badge != RibbonBadgeKind.None)
        {
            Brush badgeBrush = ResolveBadgeBrush(resources, badge);
            double diameter = LargeBadgeDiameter * (size / (double)LargeSize);
            double radius = diameter / 2.0;
            var center = new Point(size - radius - 0.5, size - radius - 0.5);
            var cutoutPen = new Pen(cutoutBrush, size >= LargeSize ? 1.5 : 1.0);
            group.Children.Add(new GeometryDrawing(
                badgeBrush,
                cutoutPen,
                new EllipseGeometry(center, radius - 0.75, radius - 0.75)));
        }

        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static Brush ResolveBadgeBrush(ResourceDictionary resources, RibbonBadgeKind badge)
    {
        string key = badge switch
        {
            RibbonBadgeKind.Ok => "Bn.Ok",
            RibbonBadgeKind.Accent => "Bn.Accent",
            RibbonBadgeKind.Warn => "Bn.Warn",
            RibbonBadgeKind.Err => "Bn.Err",
            _ => "Bn.Text3",
        };
        return (resources[key] as Brush) ?? Brushes.Gray;
    }
}
