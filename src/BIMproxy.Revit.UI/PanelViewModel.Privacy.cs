// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>Privacy part of the view model: "What the AI sees" in History detail and one-shot reveal.</summary>
public sealed partial class PanelViewModel
{
    private IAliasTableProvider? _aliasTables;
    private IRevealController? _revealController;
    private ICommand? _revealAliasCommand;
    private int _aiViewGeneration;
    private string _aiViewSummary = string.Empty;
    private PrivacyLevelChoice? _privacyChoice;
    private ICommand? _setPrivacyLevelCommand;
    private ICommand? _confirmPrivacyOpenCommand;
    private ICommand? _cancelPrivacyOpenCommand;

    /// <summary>Gets the rows of "What the AI sees" for the selected History call.</summary>
    public ObservableCollection<AiViewRow> AiViewRows { get; } = [];

    /// <summary>Gets the images the AI received in the selected History call (vision tools).</summary>
    public ObservableCollection<ImageSource> AiViewImages { get; } = [];

    /// <summary>Gets the summary line of "What the AI sees".</summary>
    public string AiViewSummary
    {
        get => _aiViewSummary;
        private set
        {
            if (!string.Equals(_aiViewSummary, value, StringComparison.Ordinal))
            {
                _aiViewSummary = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Gets the "What the AI sees" tab header.</summary>
    public string HistoryTabAiView => UiStrings.Get("History_TabAiView");

    /// <summary>Gets the Settings Privacy description (one anonymization mode, no choice to make).</summary>
    public string SettingsPrivacyDescription => UiStrings.Get("Settings_PrivacyDescription");

    /// <summary>Gets the privacy level the running session uses (read from the settings at startup; a change in Settings applies at the next start).</summary>
    public PrivacyLevel PrivacyLevel => _hostInfo.PrivacyLevel;

    /// <summary>Gets the label of the Protected choice.</summary>
    public string SettingsPrivacyProtected => UiStrings.Get("Privacy_Protected");

    /// <summary>Gets the label of the Strict choice.</summary>
    public string SettingsPrivacyStrict => UiStrings.Get("Privacy_Strict");

    /// <summary>Gets the label of the Open choice.</summary>
    public string SettingsPrivacyOpen => UiStrings.Get("Privacy_Open");

    /// <summary>Gets the one-line description of the Protected choice.</summary>
    public string SettingsPrivacyLineProtected => UiStrings.Get("Settings_PrivacyLineProtected");

    /// <summary>Gets the one-line description of the Strict choice.</summary>
    public string SettingsPrivacyLineStrict => UiStrings.Get("Settings_PrivacyLineStrict");

    /// <summary>Gets the one-line description of the Open choice.</summary>
    public string SettingsPrivacyLineOpen => UiStrings.Get("Settings_PrivacyLineOpen");

    /// <summary>Gets the line that names the level the running Revit session uses.</summary>
    public string SettingsPrivacyInUse => UiStrings.Format("Settings_PrivacyInUse", LevelLabel(PrivacyLevel));

    /// <summary>Gets the line that names the level chosen for the next start.</summary>
    public string SettingsPrivacyPending => UiStrings.Format("Settings_PrivacyPending", LevelLabel(RequestedPrivacyLevel));

    /// <summary>Gets a value indicating whether the chosen level differs from the one in use (it applies at the next start).</summary>
    public bool IsPrivacyChangePending => PrivacyChoice.IsChangePending;

    /// <summary>Gets the title of the confirmation shown before Open is chosen.</summary>
    public string SettingsPrivacyOpenTitle => UiStrings.Get("Settings_PrivacyOpenTitle");

    /// <summary>Gets the text of the confirmation shown before Open is chosen: what Open means, plainly.</summary>
    public string SettingsPrivacyOpenBody => UiStrings.Get("Settings_PrivacyOpenBody");

    /// <summary>Gets the label of the button that confirms Open.</summary>
    public string SettingsPrivacyOpenConfirm => UiStrings.Get("Settings_PrivacyOpenConfirm");

    /// <summary>Gets the label of the safe button (default) that keeps the protection.</summary>
    public string SettingsPrivacyOpenCancel => UiStrings.Get("Settings_PrivacyOpenCancel");

    /// <summary>Gets a value indicating whether the Open confirmation is displayed.</summary>
    public bool PrivacyOpenConfirmationVisible => PrivacyChoice.OpenConfirmationPending;

    /// <summary>Gets the level written in the settings (the one the next Revit start applies).</summary>
    public PrivacyLevel RequestedPrivacyLevel => PrivacyChoice.Requested;

    /// <summary>Gets a value indicating whether Protected is the chosen level.</summary>
    public bool IsPrivacyProtected => RequestedPrivacyLevel == PrivacyLevel.Protected;

    /// <summary>Gets a value indicating whether Strict is the chosen level.</summary>
    public bool IsPrivacyStrict => RequestedPrivacyLevel == PrivacyLevel.Strict;

    /// <summary>Gets a value indicating whether Open is the chosen level.</summary>
    public bool IsPrivacyOpen => RequestedPrivacyLevel == PrivacyLevel.Open;

    /// <summary>Gets the command that chooses the level; the parameter is <c>protected</c>, <c>strict</c> or <c>open</c> (Open asks for confirmation first).</summary>
    public ICommand SetPrivacyLevelCommand => _setPrivacyLevelCommand ??= new RelayCommand(parameter => ApplyPrivacyOutcome(PrivacyChoice.Choose(parameter as string)));

    /// <summary>Gets the command that confirms Open.</summary>
    public ICommand ConfirmPrivacyOpenCommand => _confirmPrivacyOpenCommand ??= new RelayCommand(() => ApplyPrivacyOutcome(PrivacyChoice.Confirm()));

    /// <summary>Gets the command that cancels the Open confirmation (the safe choice).</summary>
    public ICommand CancelPrivacyOpenCommand => _cancelPrivacyOpenCommand ??= new RelayCommand(() =>
    {
        PrivacyChoice.Cancel();
        NotifyPrivacy();
    });

    // The selector rules live in PrivacyLevelChoice (unit tested). Only this panel changes the level: the AI has no tool for it (ADR 0016).
    private PrivacyLevelChoice PrivacyChoice => _privacyChoice ??= new PrivacyLevelChoice(_settingsStore, _hostInfo.PrivacyLevel);

    private static string LevelLabel(PrivacyLevel level) => level switch
    {
        PrivacyLevel.Strict => UiStrings.Get("Privacy_Strict"),
        PrivacyLevel.Open => UiStrings.Get("Privacy_Open"),
        _ => UiStrings.Get("Privacy_Protected"),
    };

    private void ApplyPrivacyOutcome(PrivacyChoiceOutcome outcome)
    {
        if (outcome == PrivacyChoiceOutcome.SaveFailed)
        {
            ShowToast(UiStrings.Get("Settings_PrivacySaveFailed"));
        }

        NotifyPrivacy();
    }

    private void NotifyPrivacy()
    {
        OnPropertyChanged(nameof(IsPrivacyProtected));
        OnPropertyChanged(nameof(IsPrivacyStrict));
        OnPropertyChanged(nameof(IsPrivacyOpen));
        OnPropertyChanged(nameof(IsPrivacyChangePending));
        OnPropertyChanged(nameof(SettingsPrivacyPending));
        OnPropertyChanged(nameof(PrivacyOpenConfirmationVisible));
        OnPropertyChanged(nameof(IsSettingsConfirmationOpen));
    }

    /// <summary>Gets the command invoked by the "Send in clear for this request" button on a masked alias.</summary>
    public ICommand RevealAliasCommand =>
        _revealAliasCommand ??= new RelayCommand(param =>
        {
            if (param is AiViewSegmentRow segment)
            {
                _ = TryRevealAlias(segment.ProjectKey, segment.Text);
            }
        });

    /// <summary>Connects the alias tables used to show real values next to aliases (called by the add-in at startup).</summary>
    /// <param name="aliasTables">Per-project alias tables, read off the UI thread.</param>
    public void AttachAliasTables(IAliasTableProvider aliasTables)
    {
        _aliasTables = aliasTables ?? throw new ArgumentNullException(nameof(aliasTables));
        RefreshAiView();
    }

    /// <summary>Connects the one-shot reveal controller so the user can allow one alias in clear for the next response.</summary>
    /// <param name="revealController">One-shot reveal controller.</param>
    public void AttachReveal(IRevealController revealController)
    {
        if (_revealController is not null)
        {
            _revealController.Changed -= OnRevealStateChanged;
        }

        _revealController = revealController ?? throw new ArgumentNullException(nameof(revealController));
        _revealController.Changed += OnRevealStateChanged;
        RefreshAiView();
    }

    /// <summary>Authorizes a one-shot clear-text reveal for <paramref name="alias"/> on <paramref name="projectKey"/>.</summary>
    /// <param name="projectKey">Project key.</param>
    /// <param name="alias">BIMproxy alias token (e.g. <c>PROJECT_1</c>).</param>
    /// <returns>True when armed for the next response of the active MCP session.</returns>
    public bool TryRevealAlias(string? projectKey, string? alias)
    {
        if (_disposed || _revealController is null || string.IsNullOrWhiteSpace(projectKey) || string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        bool authorized = _revealController.AuthorizeReveal(projectKey!, alias!);
        if (authorized)
        {
            ShowToast(UiStrings.Format("AiView_RevealArmedToast", alias!));
            RefreshAiView();
            _ = RefreshHistoryAsync();
        }
        else
        {
            ShowToast(UiStrings.Get("AiView_RevealNoSessionToast"));
        }

        return authorized;
    }

    private void DisposeReveal()
    {
        if (_revealController is not null)
        {
            _revealController.Changed -= OnRevealStateChanged;
        }
    }

    private void OnRevealStateChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (!_disposed)
            {
                RefreshAiView();
            }
        });

    /// <summary>Rebuilds "What the AI sees" for the selected call; the alias table is read off the UI thread.</summary>
    private void RefreshAiView()
    {
        int generation = ++_aiViewGeneration;
        AuditEntry? entry = SelectedHistoryItem?.Record?.Entry;
        AiViewRows.Clear();
        AiViewImages.Clear();
        if (entry is null)
        {
            AiViewSummary = string.Empty;
            return;
        }

        IAliasTableProvider? tables = _aliasTables;
        _ = Task.Run(() => ComputeAiView(entry, tables)).ContinueWith(
            task =>
            {
                if (generation == _aiViewGeneration && task.Status == TaskStatus.RanToCompletion)
                {
                    ApplyAiView(task.Result.Preview, task.Result.HasTable, task.Result.Images, entry.ProjectKey);
                }
            },
            TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Rebuilds "What the AI sees" on the calling thread (off-screen captures only).</summary>
    private void RefreshAiViewNow()
    {
        ++_aiViewGeneration;
        AiViewRows.Clear();
        AiViewImages.Clear();
        AuditEntry? entry = SelectedHistoryItem?.Record?.Entry;
        if (entry is null)
        {
            AiViewSummary = string.Empty;
            return;
        }

        (AiViewPreview preview, bool hasTable, IReadOnlyList<ImageSource> images) = ComputeAiView(entry, _aliasTables);
        ApplyAiView(preview, hasTable, images, entry.ProjectKey);
    }

    private static (AiViewPreview Preview, bool HasTable, IReadOnlyList<ImageSource> Images) ComputeAiView(AuditEntry entry, IAliasTableProvider? tables)
    {
        AliasTable? table = tables is not null && entry.ProjectKey is not null ? tables.GetTable(entry.ProjectKey) : null;
        Func<string, string?>? resolve = table is null
            ? null
            : alias => table.TryResolve(alias, out string value) ? value : null;
        AiViewPreview preview = AiViewPreviewBuilder.Build(entry.ResponseJson, resolve);
        return (preview, table is not null, preview.Images.Select(Decode).OfType<ImageSource>().ToList());
    }

    // Decoded off the UI thread and frozen; an unreadable image is skipped (the raw response tab still shows it).
    private static BitmapImage? Decode(AiViewImage image)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = new MemoryStream(Convert.FromBase64String(image.Base64Data));
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or IOException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("BIMproxy: an image of the history could not be decoded: " + ex.Message);
            return null;
        }
    }
    private void ApplyAiView(AiViewPreview preview, bool hasTable, IReadOnlyList<ImageSource> images, string? projectKey)
    {
        AiViewRows.Clear();
        AiViewImages.Clear();
        foreach (ImageSource image in images)
        {
            AiViewImages.Add(image);
        }

        IRevealController? reveal = _revealController;
        foreach (AiViewItem item in preview.Items)
        {
            AiViewRows.Add(AiViewRow.From(item, projectKey, alias => reveal?.IsPending(projectKey, alias) == true));
        }

        var parts = new List<string>
        {
            preview.Items.Count == 0
                ? UiStrings.Format("AiView_Nothing", preview.UnchangedValues.ToString(CultureInfo.CurrentCulture))
                : UiStrings.Format("AiView_Summary", preview.Items.Count.ToString(CultureInfo.CurrentCulture), preview.UnchangedValues.ToString(CultureInfo.CurrentCulture)),
        };
        if (preview.Items.Count > 0 && !hasTable)
        {
            parts.Add(UiStrings.Get("AiView_NoTable"));
        }

        if (preview.Truncated)
        {
            parts.Add(UiStrings.Get("AiView_Truncated"));
        }

        if (images.Count > 0)
        {
            parts.Add(UiStrings.Format("AiView_Images", images.Count.ToString(CultureInfo.CurrentCulture)));
        }

        AiViewSummary = string.Join(" ", parts);
    }
}

/// <summary>One text value of "What the AI sees".</summary>
/// <param name="Path">Where the value is in the response.</param>
/// <param name="Segments">The value split into pieces.</param>
public sealed record AiViewRow(string Path, IReadOnlyList<AiViewSegmentRow> Segments)
{
    /// <summary>Builds a row for display.</summary>
    /// <param name="item">The preview item.</param>
    /// <param name="projectKey">Project key owning the aliases in this response, if known.</param>
    /// <param name="isPendingReveal">Predicate returning true when an alias is already armed for one-shot reveal.</param>
    /// <returns>The row.</returns>
    public static AiViewRow From(AiViewItem item, string? projectKey = null, Func<string, bool>? isPendingReveal = null) =>
        new(item.Path, item.Segments.Select(s => AiViewSegmentRow.From(s, projectKey, isPendingReveal)).ToArray());
}

/// <summary>One piece of a value of "What the AI sees", ready for binding.</summary>
/// <param name="Text">What the AI received.</param>
/// <param name="IsAlias">True for an alias.</param>
/// <param name="IsMasked">True for a masked value.</param>
/// <param name="RealValue">Real value shown next to an alias (local only), or a note.</param>
/// <param name="ProjectKey">Project key owning the alias, when reveal is supported.</param>
/// <param name="CanReveal">True when the user may click "Send in clear for this request" for this alias.</param>
/// <param name="IsPendingReveal">True when this alias is currently armed for one-shot clear-text output.</param>
public sealed record AiViewSegmentRow(
    string Text,
    bool IsAlias,
    bool IsMasked,
    string RealValue,
    string? ProjectKey = null,
    bool CanReveal = false,
    bool IsPendingReveal = false)
{
    /// <summary>Gets a value indicating whether a real value or note is shown after the piece.</summary>
    public bool HasRealValue => RealValue.Length > 0;

    /// <summary>Gets a value indicating whether the piece is plain text.</summary>
    public bool IsPlain => !IsAlias && !IsMasked;

    /// <summary>Gets a value indicating whether the reveal button is currently clickable.</summary>
    public bool IsRevealAvailable => CanReveal && !IsPendingReveal;

    /// <summary>Gets the localized label for the one-shot reveal button.</summary>
    public string RevealButtonLabel => IsPendingReveal
        ? UiStrings.Get("AiView_RevealPending")
        : UiStrings.Get("AiView_RevealButton");

    /// <summary>Gets the screen-reader name for the one-shot reveal button.</summary>
    public string RevealAutomationName => UiStrings.Format("AiView_RevealAutomation", Text);

    /// <summary>Builds a display piece.</summary>
    /// <param name="segment">The preview segment.</param>
    /// <param name="projectKey">Project key owning the alias, if known.</param>
    /// <param name="isPendingReveal">Predicate returning true when this alias is already pending reveal.</param>
    /// <returns>The display piece.</returns>
    public static AiViewSegmentRow From(AiViewSegment segment, string? projectKey = null, Func<string, bool>? isPendingReveal = null) => segment.Kind switch
    {
        AiViewSegmentKind.Alias => new(
            segment.Sent,
            IsAlias: true,
            IsMasked: false,
            RealValue: segment.RealValue is null ? UiStrings.Get("AiView_Unknown") : "= " + segment.RealValue,
            ProjectKey: projectKey,
            CanReveal: segment.RealValue is not null && !string.IsNullOrEmpty(projectKey),
            IsPendingReveal: segment.RealValue is not null && !string.IsNullOrEmpty(projectKey) && isPendingReveal?.Invoke(segment.Sent) == true),
        AiViewSegmentKind.Masked => new(segment.Sent, false, true, UiStrings.Get("AiView_Masked")),
        _ => new(segment.Sent, false, false, string.Empty),
    };
}
