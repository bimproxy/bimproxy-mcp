// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>
/// Contrast of the colour pairs the UI uses, recomputed from the theme files (WCAG 2.1): a later change of the palette
/// cannot break readability silently. See docs/contributing/ui-design.md §2.
/// </summary>
public sealed class ThemeContrastTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    // Text on the surfaces it is drawn on.
    [InlineData("Text", "Bg", 4.5)]
    [InlineData("Text", "Surface", 4.5)]
    [InlineData("Text", "Surface2", 4.5)]
    [InlineData("Text", "Selected", 4.5)]
    [InlineData("Text2", "Bg", 4.5)]
    [InlineData("Text2", "Surface", 4.5)]
    [InlineData("Text2", "Surface2", 4.5)]
    [InlineData("Text2", "Selected", 4.5)]
    // The third text level is only used on the page and on cards (never on the rail, a hover or a selection).
    [InlineData("Text3", "Bg", 4.5)]
    [InlineData("Text3", "Surface", 4.5)]
    // Links and action rows.
    [InlineData("Accent", "Bg", 4.5)]
    [InlineData("Accent", "Surface", 4.5)]
    [InlineData("AccentText", "Accent", 4.5)]
    // State colours used as text.
    [InlineData("Ok", "Surface", 4.5)]
    [InlineData("Err", "Surface", 4.5)]
    [InlineData("Err", "Bg", 4.5)]
    [InlineData("Warn", "Surface", 4.5)]
    [InlineData("Warn", "WarnBg", 4.5)]
    [InlineData("Text", "WarnBg", 4.5)]
    [InlineData("Text2", "WarnBg", 4.5)]
    [InlineData("ToastText", "ToastBg", 4.5)]
    // Text typed or chosen in a field, on its fill.
    [InlineData("Text", "Field", 4.5)]
    [InlineData("Text2", "Field", 4.5)]
    // Outlines of radios: a control must be visible on a card and on the page (3:1).
    [InlineData("ControlBorder", "Surface", 3.0)]
    [InlineData("ControlBorder", "Bg", 3.0)]
    [InlineData("SwitchOff", "Surface", 3.0)]
    [InlineData("SwitchOn", "Surface", 3.0)]
    public void A_colour_pair_is_readable_in_the_light_and_dark_themes(string foreground, string background, double needed)
    {
        foreach (string theme in new[] { "Light", "Dark" })
        {
            Dictionary<string, string> colours = Colours(theme);
            double ratio = Contrast(colours["Bn.Color." + foreground], colours["Bn.Color." + background]);

            ratio.Should().BeGreaterThanOrEqualTo(
                needed,
                "{0} on {1} in the {2} theme has a contrast of {3:0.00}",
                foreground,
                background,
                theme,
                ratio);
        }
    }

    [Fact]
    public void The_separator_colour_is_not_the_outline_of_controls()
    {
        // The hairline between rows is deliberately faint; it cannot outline an input. This pins why the control
        // border token exists.
        Dictionary<string, string> light = Colours("Light");

        Contrast(light["Bn.Color.Border"], light["Bn.Color.Surface"]).Should().BeLessThan(3.0);
        light["Bn.Color.ControlBorder"].Should().NotBe(light["Bn.Color.Border"]);
    }

    [Fact]
    public void The_three_themes_define_the_same_brushes()
    {
        string[] light = BrushKeys("Light");
        string[] dark = BrushKeys("Dark");
        string[] highContrast = BrushKeys("HighContrast");

        light.Should().NotBeEmpty();
        dark.Should().BeEquivalentTo(light, "a brush missing in one theme is a missing colour at run time");
        highContrast.Should().BeEquivalentTo(light, "Windows high contrast maps every brush to a system colour");
    }

    [Fact]
    public void The_light_and_dark_themes_define_the_same_colours()
    {
        Colours("Dark").Keys.Should().BeEquivalentTo(Colours("Light").Keys);
    }

    private static double Contrast(string first, string second)
    {
        double a = Luminance(first);
        double b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(string hex)
    {
        string value = hex.Trim().TrimStart('#');
        value.Length.Should().Be(6, "the pairs of this test are opaque colours ({0})", hex);
        double Channel(int offset)
        {
            double c = int.Parse(value.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(0)) + (0.7152 * Channel(2)) + (0.0722 * Channel(4));
    }

    private static Dictionary<string, string> Colours(string theme) =>
        Load(theme).Root!.Elements()
            .Where(e => e.Name.LocalName == "Color")
            .ToDictionary(e => (string)e.Attribute(Xaml + "Key")!, e => e.Value, StringComparer.Ordinal);

    private static string[] BrushKeys(string theme) =>
        Load(theme).Root!.Elements()
            .Where(e => e.Name.LocalName == "SolidColorBrush")
            .Select(e => (string)e.Attribute(Xaml + "Key")!)
            .ToArray();

    private static XDocument Load(string theme) =>
        XDocument.Load(Path.Combine(FindThemes(), "Tokens." + theme + ".xaml"));

    private static string FindThemes()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "src", "BIMproxy.Revit.UI", "Themes");
    }
}
