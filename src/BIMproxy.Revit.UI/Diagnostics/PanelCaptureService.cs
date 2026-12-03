// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Overlay;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.Themes;
using BIMproxy.Revit.UI.ViewModels;
using BIMproxy.Revit.UI.Views;

namespace BIMproxy.Revit.UI.Diagnostics;

/// <summary>One PNG screenshot produced by <see cref="PanelCaptureService"/>.</summary>
/// <param name="View">View name (compact, activity, history, approvals, settings, status, menu, pill-working, pill-done, pill-failed, approval, expert-settings, script-approval).</param>
/// <param name="Theme">Theme name (light or dark).</param>
/// <param name="Scale">DPI scale factor (1 or 2).</param>
/// <param name="Path">Absolute PNG file path.</param>
/// <param name="PixelWidth">Output pixel width.</param>
/// <param name="PixelHeight">Output pixel height.</param>
public sealed record CapturedPanelImage(
    string View,
    string Theme,
    int Scale,
    string Path,
    int PixelWidth,
    int PixelHeight);

/// <summary>
/// Renders the BIMproxy compact panel and each expanded page off-screen with <see cref="RenderTargetBitmap"/>
/// at 1x (96 DPI) and 2x (192 DPI) into PNG files. Used only by the Debug-only <c>bimproxy/dev/capturePanel</c> RPC.
/// </summary>
public static class PanelCaptureService
{
    /// <summary>Default logical width of the compact panel capture (docs/ui-design.md §5: 300–360 px).</summary>
    public const double CompactWidth = 340;

    /// <summary>Default logical height of the compact panel capture.</summary>
    public const double CompactHeight = 680;

    /// <summary>Default logical width of expanded page captures (min 900 × 560).</summary>
    public const double ExpandedWidth = 1040;

    /// <summary>Default logical height of expanded page captures.</summary>
    public const double ExpandedHeight = 680;

    /// <summary>Logical width of the Expert mode settings section capture (the width of the Settings page content).</summary>
    public const double SectionWidth = 760;


    /// <summary>Gets the names of every view the capture can produce (what <c>view = all</c> renders).</summary>
    public static IReadOnlyList<string> ViewNames => AllViews;

    private static readonly string[] OverlayViews = ["menu", "pill-working", "pill-done", "pill-failed", "approval", "expert-settings", "script-approval"];

    private static readonly string[] AllViews = ["compact", "activity", "history", "approvals", "settings", "status", .. OverlayViews];

    /// <summary>Renders the requested view(s) in the requested theme at 1x and 2x DPI into <paramref name="outputDirectory"/>.</summary>
    /// <param name="viewModel">Live BIMproxy view model (carries the current session activity and history).</param>
    /// <param name="dispatcher">WPF UI dispatcher.</param>
    /// <param name="theme">Theme name: <c>light</c> or <c>dark</c>.</param>
    /// <param name="view">View name: <c>compact</c>, <c>activity</c>, <c>history</c>, <c>approvals</c>, <c>settings</c>, <c>status</c>, or <c>all</c>.</param>
    /// <param name="outputDirectory">Existing or creatable absolute directory path.</param>
    /// <returns>The captured PNG descriptors.</returns>
    public static IReadOnlyList<CapturedPanelImage> Capture(
        PanelViewModel viewModel,
        Dispatcher dispatcher,
        string theme,
        string view,
        string outputDirectory)
    {
        if (viewModel is null)
        {
            throw new ArgumentNullException(nameof(viewModel));
        }

        if (dispatcher is null)
        {
            throw new ArgumentNullException(nameof(dispatcher));
        }

        if (string.IsNullOrWhiteSpace(outputDirectory) || !Path.IsPathRooted(outputDirectory))
        {
            throw new ArgumentException("outputDirectory must be an absolute path.", nameof(outputDirectory));
        }

        BimproxyTheme mode = ParseTheme(theme, out string themeKey);
        string[] views = ResolveViews(view);
        Directory.CreateDirectory(outputDirectory);

        return dispatcher.Invoke(() => RenderOnUiThread(viewModel, mode, themeKey, views, outputDirectory));
    }

    private static List<CapturedPanelImage> RenderOnUiThread(
        PanelViewModel viewModel,
        BimproxyTheme mode,
        string themeKey,
        string[] views,
        string outputDirectory)
    {
        viewModel.PrepareForCapture();
        ExpandedPage previousPage = viewModel.SelectedPage;
        var results = new List<CapturedPanelImage>(views.Length * 2);

        try
        {
            for (int i = 0; i < views.Length; i++)
            {
                string viewKey = views[i];
                FrameworkElement visual;
                double width;
                double height;

                if (Array.IndexOf(OverlayViews, viewKey) >= 0)
                {
                    visual = BuildOverlayVisual(viewKey, viewModel);
                    ThemeManager.ApplyToElement(visual, mode);

                    // Size to the content. Cards of an ItemsControl exist only after a first layout pass, so lay out once,
                    // then measure again: measuring only once clips the cards (no "Requested by" line, no buttons).
                    visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    visual.Arrange(new Rect(visual.DesiredSize));
                    visual.UpdateLayout();
                    visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    width = Math.Ceiling(visual.DesiredSize.Width);
                    height = Math.Ceiling(visual.DesiredSize.Height);
                }
                else if (string.Equals(viewKey, "compact", StringComparison.Ordinal))
                {
                    visual = new BimproxyPanel { DataContext = viewModel };
                    width = CompactWidth;
                    height = CompactHeight;
                }
                else
                {
                    viewModel.SelectedPage = ParseExpandedPage(viewKey);
                    visual = new ExpandedView { DataContext = viewModel };
                    width = ExpandedWidth;
                    height = ExpandedHeight;
                }

                ThemeManager.ApplyToElement(visual, mode);
                visual.Width = width;
                visual.Height = height;
                visual.Measure(new Size(width, height));
                visual.Arrange(new Rect(0, 0, width, height));
                visual.UpdateLayout();

                int[] scales = [1, 2];
                for (int s = 0; s < scales.Length; s++)
                {
                    int scale = scales[s];
                    double dpi = 96.0 * scale;
                    int pixelWidth = (int)Math.Round(width * scale);
                    int pixelHeight = (int)Math.Round(height * scale);

                    var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi, dpi, PixelFormats.Pbgra32);
                    bitmap.Render(visual);

                    string fileName = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}-{1}-{2}x.png",
                        viewKey,
                        themeKey,
                        scale);
                    string filePath = Path.Combine(outputDirectory, fileName);

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        encoder.Save(stream);
                    }

                    results.Add(new CapturedPanelImage(viewKey, themeKey, scale, filePath, pixelWidth, pixelHeight));
                }
            }
        }
        finally
        {
            viewModel.SelectedPage = previousPage;
        }

        return results;
    }

    // The overlay views are drawn over a plain backdrop so the card edges and the shadowless hairline are visible in the PNG.
    private static System.Windows.Controls.Border BuildOverlayVisual(string viewKey, PanelViewModel viewModel)
    {
        FrameworkElement content;
        if (string.Equals(viewKey, "menu", StringComparison.Ordinal))
        {
            content = new OverlayMenuView { DataContext = viewModel };
        }
        else if (string.Equals(viewKey, "expert-settings", StringComparison.Ordinal))
        {
            // The Expert mode section of the Settings page, as it is now (set the state with the dev method bimproxy/dev/expertMode first).
            content = new ExpertSettingsSection { DataContext = viewModel, Width = SectionWidth };
        }
        else
        {
            var sample = new OverlayViewModel { IsReducedMotion = true };
            var noop = new RelayCommand(() => { });
            switch (viewKey)
            {
                case "pill-working":
                    sample.PillKind = OverlayPillKind.Working;
                    sample.PillLabel = UiStrings.Get(FeedbackRules.WorkingLabelKey);
                    sample.PillActionLabel = UiStrings.Get(FeedbackRules.SeeDetailsKey);
                    sample.PillActionCommand = noop;
                    sample.HasPill = true;
                    break;
                case "pill-done":
                    sample.PillKind = OverlayPillKind.Done;
                    sample.PillLabel = UiStrings.Get(FeedbackRules.DoneLabelKey);
                    sample.PillIconKey = "Icon.Check";
                    sample.PillTone = UiTone.Ok;
                    sample.PillActionLabel = UiStrings.Get(FeedbackRules.SeeDetailsKey);
                    sample.PillActionCommand = noop;
                    sample.HasPill = true;
                    break;
                case "pill-failed":
                    sample.PillKind = OverlayPillKind.Failed;
                    sample.PillLabel = UiStrings.Get(FeedbackRules.FailedLabelKey);
                    sample.PillIconKey = "Icon.WarningTriangle";
                    sample.PillTone = UiTone.Err;
                    sample.PillActionLabel = UiStrings.Get(FeedbackRules.SeeDetailsKey);
                    sample.PillActionCommand = noop;
                    sample.HasPill = true;
                    break;
                case "script-approval":
                    sample.Approvals.Add(new OverlayApprovalItem(
                        "sample",
                        UiStrings.ToolActiveLabel("execute_csharp"),
                        "Rename every view whose name contains 'Copy' by replacing it with 'Archive'." + System.Environment.NewLine + UiStrings.Get("ScriptApproval_Note_files_and_network"),
                        UiStrings.Format("Overlay_RequestedBy", ClientDisplayName.ClaudeCodeName),
                        UiStrings.Get("Overlay_Allow"),
                        UiStrings.Get("Overlay_Refuse"),
                        noop,
                        noop)
                    {
                        Code = SampleCode,
                        ShowCodeLabel = UiStrings.Get("Overlay_ShowCode"),
                        HideCodeLabel = UiStrings.Get("Overlay_HideCode"),
                        IsCodeVisible = true,
                    });
                    break;
                default:
                    sample.Approvals.Add(new OverlayApprovalItem(
                        "sample",
                        UiStrings.ToolActiveLabel("create_level"),
                        UiStrings.ImpactSentence(1, 0, 0),
                        UiStrings.Format("Overlay_RequestedBy", ClientDisplayName.ClaudeCodeName),
                        UiStrings.Get("Overlay_Allow"),
                        UiStrings.Get("Overlay_Refuse"),
                        noop,
                        noop));
                    sample.MoreText = UiStrings.Format("Overlay_MoreApprovals", 2);
                    break;
            }

            content = new OverlayStackView { DataContext = sample };
        }

        var backdrop = new System.Windows.Controls.Border { Padding = new Thickness(20), Child = content };
        backdrop.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "Bn.Bg");
        return backdrop;
    }

    private const string SampleCode = """
        var views = new FilteredElementCollector(ctx.Document)
            .OfClass(typeof(View)).Cast<View>()
            .Where(v => !v.IsTemplate && v.Name.Contains("Copy"))
            .ToList();

        using (var transaction = new Transaction(ctx.Document, "Rename copied views"))
        {
            transaction.Start();
            foreach (View view in views)
            {
                view.Name = view.Name.Replace("Copy", "Archive");
            }

            transaction.Commit();
        }

        ctx.Log("renamed: " + views.Count);
        ctx.Return(views.Count);
        """;

    private static BimproxyTheme ParseTheme(string? theme, out string normalizedKey)
    {
        if (string.Equals(theme?.Trim(), "dark", StringComparison.OrdinalIgnoreCase))
        {
            normalizedKey = "dark";
            return BimproxyTheme.Dark;
        }

        if (string.IsNullOrWhiteSpace(theme) || string.Equals(theme?.Trim(), "light", StringComparison.OrdinalIgnoreCase))
        {
            normalizedKey = "light";
            return BimproxyTheme.Light;
        }

        throw new ArgumentException("Unknown theme; expected 'light' or 'dark'.", nameof(theme));
    }

    private static string[] ResolveViews(string? view)
    {
        if (string.IsNullOrWhiteSpace(view))
        {
            return ["compact"];
        }

        string key = view!.Trim().ToLowerInvariant();
        if (string.Equals(key, "all", StringComparison.Ordinal))
        {
            return AllViews;
        }

        for (int i = 0; i < AllViews.Length; i++)
        {
            if (string.Equals(AllViews[i], key, StringComparison.Ordinal))
            {
                return [key];
            }
        }

        throw new ArgumentException("Unknown view; expected 'compact', 'activity', 'history', 'approvals', 'settings', 'status', 'menu', 'pill-working', 'pill-done', 'pill-failed', 'approval', 'expert-settings', 'script-approval', or 'all'.", nameof(view));
    }

    private static ExpandedPage ParseExpandedPage(string viewKey) => viewKey switch
    {
        "activity" => ExpandedPage.Activity,
        "history" => ExpandedPage.History,
        "approvals" => ExpandedPage.Approvals,
        "settings" => ExpandedPage.Settings,
        "status" => ExpandedPage.Status,
        _ => ExpandedPage.History,
    };
}
