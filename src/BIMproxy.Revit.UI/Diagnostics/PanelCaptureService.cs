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
/// <param name="View">View name (compact, status, history, the settings views, menu, the pill-* views, approval, expert-settings, script-approval).</param>
/// <param name="Theme">Theme name (light or dark).</param>
/// <param name="Language">Language of the texts (en or fr).</param>
/// <param name="Scale">Display scale in percent (100 or 150).</param>
/// <param name="Path">Absolute PNG file path.</param>
/// <param name="PixelWidth">Output pixel width.</param>
/// <param name="PixelHeight">Output pixel height.</param>
public sealed record CapturedPanelImage(
    string View,
    string Theme,
    string Language,
    int Scale,
    string Path,
    int PixelWidth,
    int PixelHeight);

/// <summary>
/// Renders the BIMproxy compact panel and each expanded page off-screen with <see cref="RenderTargetBitmap"/>
/// at 100 % (96 DPI) and 150 % (144 DPI), in English or French, into PNG files. Used only by the Debug-only <c>bimproxy/dev/capturePanel</c> RPC.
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

    private static readonly string[] OverlayViews = ["menu", "pill-working", "pill-pending", "pill-pending-one", "pill-attention-failed", "pill-attention-blocked", "pill-attention-refused", "approval", "expert-settings", "script-approval"];

    // The Settings page, its states and its sub-pages. Each one is drawn at the full height of its content.
    private static readonly string[] SettingsViews = ["settings", "settings-privacy-open", "settings-safety", "settings-expert", "settings-expert-warning"];

    private static readonly string[] AllViews = ["compact", "status", "history", .. SettingsViews, .. OverlayViews];

    /// <summary>Renders the requested view(s) in the requested theme and language at 100 % and 150 % into <paramref name="outputDirectory"/>.</summary>
    /// <param name="viewModel">Live BIMproxy view model (carries the current session activity and history).</param>
    /// <param name="dispatcher">WPF UI dispatcher.</param>
    /// <param name="theme">Theme name: <c>light</c> or <c>dark</c>.</param>
    /// <param name="view">One of <see cref="ViewNames"/> (<c>compact</c>, <c>status</c>, <c>history</c>, <c>settings</c>, ...), or <c>all</c>.</param>
    /// <param name="outputDirectory">Existing or creatable absolute directory path.</param>
    /// <param name="language">Language of the texts, <c>en</c> or <c>fr</c>; null keeps the language of Revit. It applies to the capture only.</param>
    /// <returns>The captured PNG descriptors.</returns>
    public static IReadOnlyList<CapturedPanelImage> Capture(
        PanelViewModel viewModel,
        Dispatcher dispatcher,
        string theme,
        string view,
        string outputDirectory,
        string? language = null)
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
        CultureInfo? culture = ParseLanguage(language, out string languageKey);
        string[] views = ResolveViews(view);
        Directory.CreateDirectory(outputDirectory);

        return dispatcher.Invoke(() =>
        {
            // The language applies to the capture only: the culture of the UI thread is put back afterwards.
            CultureInfo previousUi = CultureInfo.CurrentUICulture;
            CultureInfo previous = CultureInfo.CurrentCulture;
            if (culture is not null)
            {
                CultureInfo.CurrentUICulture = culture;
                CultureInfo.CurrentCulture = culture;
            }

            try
            {
                return RenderOnUiThread(viewModel, mode, themeKey, languageKey, views, outputDirectory);
            }
            finally
            {
                CultureInfo.CurrentUICulture = previousUi;
                CultureInfo.CurrentCulture = previous;
            }
        });
    }

    private static CultureInfo? ParseLanguage(string? language, out string languageKey)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            languageKey = string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "fr", StringComparison.Ordinal) ? "fr" : "en";
            return null;
        }

        string key = language!.Trim().ToLowerInvariant();
        if (string.Equals(key, "en", StringComparison.Ordinal) || string.Equals(key, "fr", StringComparison.Ordinal))
        {
            languageKey = key;
            return CultureInfo.GetCultureInfo(key);
        }

        throw new ArgumentException("Unknown language; expected 'en' or 'fr'.", nameof(language));
    }

    private static List<CapturedPanelImage> RenderOnUiThread(
        PanelViewModel viewModel,
        BimproxyTheme mode,
        string themeKey,
        string languageKey,
        string[] views,
        string outputDirectory)
    {
        viewModel.PrepareForCapture();
        ExpandedPage previousPage = viewModel.SelectedPage;
        SettingsSubPage previousSubPage = viewModel.SettingsSubPage;
        var results = new List<CapturedPanelImage>(views.Length * 2);
        Action? restoreState = null;

        try
        {
            for (int i = 0; i < views.Length; i++)
            {
                string viewKey = views[i];
                FrameworkElement visual;
                double width;
                double height;
                restoreState?.Invoke();
                restoreState = null;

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
                    restoreState = PrepareSettingsState(viewKey, viewModel);
                    visual = new ExpandedView { DataContext = viewModel };
                    width = ExpandedWidth;
                    height = ExpandedHeight;
                }

                ThemeManager.ApplyToElement(visual, mode);
                Layout(visual, width, height);
                if (Array.IndexOf(SettingsViews, viewKey) >= 0 || string.Equals(viewKey, "status", StringComparison.Ordinal))
                {
                    // Status and the settings views show all their content: the capture grows by what the page would scroll.
                    double hidden = HiddenScrollHeight(visual);
                    if (hidden > 0)
                    {
                        height = Math.Ceiling(height + hidden);
                        Layout(visual, width, height);
                    }
                }

                int[] scales = [100, 150];
                for (int s = 0; s < scales.Length; s++)
                {
                    int scale = scales[s];
                    double factor = scale / 100.0;
                    double dpi = 96.0 * factor;
                    int pixelWidth = (int)Math.Round(width * factor);
                    int pixelHeight = (int)Math.Round(height * factor);

                    var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi, dpi, PixelFormats.Pbgra32);
                    bitmap.Render(visual);

                    string fileName = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}-{1}-{2}-{3}.png",
                        viewKey,
                        themeKey,
                        languageKey,
                        scale);
                    string filePath = Path.Combine(outputDirectory, fileName);

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        encoder.Save(stream);
                    }

                    results.Add(new CapturedPanelImage(viewKey, themeKey, languageKey, scale, filePath, pixelWidth, pixelHeight));
                }
            }
        }
        finally
        {
            restoreState?.Invoke();
            viewModel.SelectedPage = previousPage;
            RestoreSubPage(viewModel, previousSubPage);
        }

        return results;
    }

    private static void Layout(FrameworkElement visual, double width, double height)
    {
        visual.Width = width;
        visual.Height = height;
        visual.Measure(new Size(width, height));
        visual.Arrange(new Rect(0, 0, width, height));
        visual.UpdateLayout();
    }

    // The largest height a visible scroll area of the visual hides below its viewport.
    private static double HiddenScrollHeight(DependencyObject root)
    {
        double hidden = 0;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            // Visibility, not IsVisible: a visual drawn off-screen has no presentation source, so IsVisible is false for all of it.
            if (child is UIElement element && element.Visibility != Visibility.Visible)
            {
                continue;
            }

            if (child is System.Windows.Controls.ScrollViewer scroll)
            {
                hidden = Math.Max(hidden, scroll.ExtentHeight - scroll.ViewportHeight);
            }

            hidden = Math.Max(hidden, HiddenScrollHeight(child));
        }

        return hidden;
    }

    // Shows the sub-page or the confirmation card a settings view is about. Nothing is saved: a confirmation card is
    // only opened (never confirmed), and only from the default state; the returned action closes it again.
    private static Action? PrepareSettingsState(string viewKey, PanelViewModel viewModel)
    {
        switch (viewKey)
        {
            case "settings":
                viewModel.SettingsBackCommand.Execute(null);
                return null;
            case "settings-privacy-open":
                viewModel.SettingsBackCommand.Execute(null);
                if (viewModel.IsPrivacyOpen || viewModel.PrivacyOpenConfirmationVisible)
                {
                    return null;
                }

                viewModel.SetPrivacyLevelCommand.Execute("open");
                return () => viewModel.CancelPrivacyOpenCommand.Execute(null);
            case "settings-safety":
                viewModel.OpenSafetyLimitsCommand.Execute(null);
                return null;
            case "settings-expert":
                viewModel.OpenExpertCommand.Execute(null);
                return null;
            case "settings-expert-warning":
                viewModel.OpenExpertCommand.Execute(null);
                if (!viewModel.IsExpertOff || viewModel.ExpertWarningVisible)
                {
                    return null;
                }

                viewModel.SetExpertModeCommand.Execute("ask");
                return () => viewModel.CancelExpertCommand.Execute(null);
            default:
                return null;
        }
    }

    private static void RestoreSubPage(PanelViewModel viewModel, SettingsSubPage subPage)
    {
        if (viewModel.SelectedPage != ExpandedPage.Settings)
        {
            return;
        }

        switch (subPage)
        {
            case SettingsSubPage.SafetyLimits:
                viewModel.OpenSafetyLimitsCommand.Execute(null);
                break;
            case SettingsSubPage.Expert:
                viewModel.OpenExpertCommand.Execute(null);
                break;
            default:
                viewModel.SettingsBackCommand.Execute(null);
                break;
        }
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
                    ApplySamplePill(sample, new OverlayPill(OverlayPillKind.Working, "sample", "create_wall", null, null, null, false), noop);
                    break;
                case "pill-pending":
                    ApplySamplePill(sample, new OverlayPill(OverlayPillKind.Pending, string.Empty, string.Empty, null, null, null, false) { ElementCount = 12 }, noop);
                    break;
                case "pill-pending-one":
                    ApplySamplePill(sample, new OverlayPill(OverlayPillKind.Pending, string.Empty, string.Empty, null, null, null, false) { ElementCount = 1 }, noop);
                    break;
                case "pill-attention-failed":
                    ApplySamplePill(
                        sample,
                        new OverlayPill(OverlayPillKind.Attention, "sample", "create_wall", BIMproxy.Contracts.Responses.ErrorCodes.RevitFailure, null, null, false) { Reason = OverlayAttentionReason.Failed },
                        noop);
                    break;
                case "pill-attention-blocked":
                    ApplySamplePill(sample, new OverlayPill(OverlayPillKind.Attention, string.Empty, string.Empty, null, null, null, false) { ElementCount = 12, Reason = OverlayAttentionReason.Blocked }, noop);
                    break;
                case "pill-attention-refused":
                    ApplySamplePill(sample, new OverlayPill(OverlayPillKind.Attention, string.Empty, string.Empty, null, null, null, false) { ElementCount = 12, Reason = OverlayAttentionReason.UndoRefused }, noop);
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

    // The same presenter as the real pill, so the capture shows exactly what the user sees.
    private static void ApplySamplePill(OverlayViewModel sample, OverlayPill pill, RelayCommand noop) =>
        PillPresenter.Apply(sample, pill, new PillActions(noop, noop, noop, noop, Workshared: false));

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

        throw new ArgumentException("Unknown view; expected 'all' or one of: " + string.Join(", ", AllViews) + ".", nameof(view));
    }

    private static ExpandedPage ParseExpandedPage(string viewKey) => viewKey switch
    {
        "history" => ExpandedPage.History,
        _ when viewKey.StartsWith("settings", StringComparison.Ordinal) => ExpandedPage.Settings,
        _ => ExpandedPage.Status,
    };
}
