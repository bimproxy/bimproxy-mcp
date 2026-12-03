// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// "Needs you" card shown whenever an approval or user-blocking Revit state waits on the user (docs/ui-design.md §3, §8).
/// Supports Enter to approve and Esc to decline when focus is inside the card and decision buttons are visible.
/// </summary>
public partial class ApprovalCard : UserControl
{
    /// <summary>Identifies the <see cref="Title"/> dependency property.</summary>
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(ApprovalCard), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Summary"/> dependency property.</summary>
    public static readonly DependencyProperty SummaryProperty = DependencyProperty.Register(
        nameof(Summary), typeof(string), typeof(ApprovalCard), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Meta"/> dependency property.</summary>
    public static readonly DependencyProperty MetaProperty = DependencyProperty.Register(
        nameof(Meta), typeof(string), typeof(ApprovalCard), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="HasDecisionButtons"/> dependency property.</summary>
    public static readonly DependencyProperty HasDecisionButtonsProperty = DependencyProperty.Register(
        nameof(HasDecisionButtons), typeof(bool), typeof(ApprovalCard), new PropertyMetadata(false));

    /// <summary>Identifies the <see cref="DetailsLabel"/> dependency property.</summary>
    public static readonly DependencyProperty DetailsLabelProperty = DependencyProperty.Register(
        nameof(DetailsLabel), typeof(string), typeof(ApprovalCard), new PropertyMetadata("Details"));

    /// <summary>Identifies the <see cref="DeclineLabel"/> dependency property.</summary>
    public static readonly DependencyProperty DeclineLabelProperty = DependencyProperty.Register(
        nameof(DeclineLabel), typeof(string), typeof(ApprovalCard), new PropertyMetadata("Decline"));

    /// <summary>Identifies the <see cref="ApproveLabel"/> dependency property.</summary>
    public static readonly DependencyProperty ApproveLabelProperty = DependencyProperty.Register(
        nameof(ApproveLabel), typeof(string), typeof(ApprovalCard), new PropertyMetadata("Approve"));

    /// <summary>Identifies the <see cref="DetailsCommand"/> dependency property.</summary>
    public static readonly DependencyProperty DetailsCommandProperty = DependencyProperty.Register(
        nameof(DetailsCommand), typeof(ICommand), typeof(ApprovalCard), new PropertyMetadata(null));

    /// <summary>Identifies the <see cref="DeclineCommand"/> dependency property.</summary>
    public static readonly DependencyProperty DeclineCommandProperty = DependencyProperty.Register(
        nameof(DeclineCommand), typeof(ICommand), typeof(ApprovalCard), new PropertyMetadata(null));

    /// <summary>Identifies the <see cref="ApproveCommand"/> dependency property.</summary>
    public static readonly DependencyProperty ApproveCommandProperty = DependencyProperty.Register(
        nameof(ApproveCommand), typeof(ICommand), typeof(ApprovalCard), new PropertyMetadata(null));

    /// <summary>Identifies the <see cref="Code"/> dependency property.</summary>
    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(ApprovalCard), new PropertyMetadata(null, OnCodeChanged));

    /// <summary>Identifies the <see cref="ShowCodeLabel"/> dependency property.</summary>
    public static readonly DependencyProperty ShowCodeLabelProperty = DependencyProperty.Register(
        nameof(ShowCodeLabel), typeof(string), typeof(ApprovalCard), new PropertyMetadata(string.Empty, OnCodeLabelChanged));

    /// <summary>Identifies the <see cref="HideCodeLabel"/> dependency property.</summary>
    public static readonly DependencyProperty HideCodeLabelProperty = DependencyProperty.Register(
        nameof(HideCodeLabel), typeof(string), typeof(ApprovalCard), new PropertyMetadata(string.Empty, OnCodeLabelChanged));

    /// <summary>Identifies the <see cref="IsCodeVisible"/> dependency property.</summary>
    public static readonly DependencyProperty IsCodeVisibleProperty = DependencyProperty.Register(
        nameof(IsCodeVisible), typeof(bool), typeof(ApprovalCard), new PropertyMetadata(false, OnCodeLabelChanged));

    /// <summary>Identifies the <see cref="ToggleCodeLabel"/> dependency property.</summary>
    public static readonly DependencyProperty ToggleCodeLabelProperty = DependencyProperty.Register(
        nameof(ToggleCodeLabel), typeof(string), typeof(ApprovalCard), new PropertyMetadata(string.Empty));

    /// <summary>Initializes a new instance.</summary>
    public ApprovalCard()
    {
        Themes.ThemeManager.EnsureStructure(this);
        InitializeComponent();
    }

    /// <summary>Gets or sets the card title.</summary>
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>Gets or sets the one-line summary.</summary>
    public string Summary
    {
        get => (string)GetValue(SummaryProperty);
        set => SetValue(SummaryProperty, value);
    }

    /// <summary>Gets or sets the optional metadata caption (reversibility, risk, remaining countdown).</summary>
    public string Meta
    {
        get => (string)GetValue(MetaProperty);
        set => SetValue(MetaProperty, value);
    }

    /// <summary>Gets or sets whether Details / Decline / Approve buttons are displayed.</summary>
    public bool HasDecisionButtons
    {
        get => (bool)GetValue(HasDecisionButtonsProperty);
        set => SetValue(HasDecisionButtonsProperty, value);
    }

    /// <summary>Gets or sets the Details button label.</summary>
    public string DetailsLabel
    {
        get => (string)GetValue(DetailsLabelProperty);
        set => SetValue(DetailsLabelProperty, value);
    }

    /// <summary>Gets or sets the Decline button label.</summary>
    public string DeclineLabel
    {
        get => (string)GetValue(DeclineLabelProperty);
        set => SetValue(DeclineLabelProperty, value);
    }

    /// <summary>Gets or sets the Approve button label.</summary>
    public string ApproveLabel
    {
        get => (string)GetValue(ApproveLabelProperty);
        set => SetValue(ApproveLabelProperty, value);
    }

    /// <summary>Gets or sets the full code of a script waiting for approval (expert mode), or null for any other request.</summary>
    public string? Code
    {
        get => (string?)GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    /// <summary>Gets or sets the label of the link that shows the code.</summary>
    public string ShowCodeLabel
    {
        get => (string)GetValue(ShowCodeLabelProperty);
        set => SetValue(ShowCodeLabelProperty, value);
    }

    /// <summary>Gets or sets the label of the link that hides the code.</summary>
    public string HideCodeLabel
    {
        get => (string)GetValue(HideCodeLabelProperty);
        set => SetValue(HideCodeLabelProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the code is shown under the summary.</summary>
    public bool IsCodeVisible
    {
        get => (bool)GetValue(IsCodeVisibleProperty);
        set => SetValue(IsCodeVisibleProperty, value);
    }

    /// <summary>Gets the current label of the show/hide code link.</summary>
    public string ToggleCodeLabel => (string)GetValue(ToggleCodeLabelProperty);

    /// <summary>Gets or sets the Details command.</summary>
    public ICommand? DetailsCommand
    {
        get => (ICommand?)GetValue(DetailsCommandProperty);
        set => SetValue(DetailsCommandProperty, value);
    }

    /// <summary>Gets or sets the Decline command.</summary>
    public ICommand? DeclineCommand
    {
        get => (ICommand?)GetValue(DeclineCommandProperty);
        set => SetValue(DeclineCommandProperty, value);
    }

    /// <summary>Gets or sets the Approve command.</summary>
    public ICommand? ApproveCommand
    {
        get => (ICommand?)GetValue(ApproveCommandProperty);
        set => SetValue(ApproveCommandProperty, value);
    }

    private static void OnCodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var card = (ApprovalCard)d;
        card.IsCodeVisible = false;
        card.UpdateToggleLabel();
    }

    private static void OnCodeLabelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ApprovalCard)d).UpdateToggleLabel();

    private void UpdateToggleLabel() =>
        SetValue(ToggleCodeLabelProperty, IsCodeVisible ? HideCodeLabel : ShowCodeLabel);

    private void OnToggleCodeClick(object sender, RoutedEventArgs e) => IsCodeVisible = !IsCodeVisible;

    private void OnCardPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!HasDecisionButtons)
        {
            return;
        }

        // Enter approves only from the card itself: on a button it presses that button (Refuse must never approve),
        // and a script is never approved with Enter, it is read first.
        bool hasCode = !string.IsNullOrEmpty(Code);
        if (e.Key == Key.Enter && e.OriginalSource is not Button && !hasCode && ApproveCommand is { } approve && approve.CanExecute(null))
        {
            approve.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && DeclineCommand is { } decline && decline.CanExecute(null))
        {
            decline.Execute(null);
            e.Handled = true;
        }
    }
}
