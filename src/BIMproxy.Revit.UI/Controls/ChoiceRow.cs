// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// One choice among a few (privacy level, script mode): a radio mark, a label and an optional line of explanation.
/// The view model decides which choice is selected (<see cref="IsSelected"/> is bound one way) and a click only sends the
/// command, so a choice that needs a confirmation is not shown as selected before the user confirms. Screen readers hear
/// a radio button with its selection state.
/// </summary>
public sealed class ChoiceRow : Button
{
    /// <summary>Identifies the <see cref="IsSelected"/> dependency property.</summary>
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.Register(
        nameof(IsSelected), typeof(bool), typeof(ChoiceRow), new PropertyMetadata(false, OnIsSelectedChanged));

    /// <summary>Identifies the <see cref="Label"/> dependency property.</summary>
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(ChoiceRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Description"/> dependency property.</summary>
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(ChoiceRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="ShowSeparator"/> dependency property.</summary>
    public static readonly DependencyProperty ShowSeparatorProperty = DependencyProperty.Register(
        nameof(ShowSeparator), typeof(bool), typeof(ChoiceRow), new PropertyMetadata(true));

    /// <summary>Identifies the <see cref="IsCaution"/> dependency property.</summary>
    public static readonly DependencyProperty IsCautionProperty = DependencyProperty.Register(
        nameof(IsCaution), typeof(bool), typeof(ChoiceRow), new PropertyMetadata(false));

    /// <summary>Gets or sets a value indicating whether this choice is the current one.</summary>
    public bool IsSelected
    {
        get => (bool)GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    /// <summary>Gets or sets the name of the choice.</summary>
    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>Gets or sets the line that says what the choice does; empty hides it.</summary>
    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether a hairline is drawn above the row (false for the first row).</summary>
    public bool ShowSeparator
    {
        get => (bool)GetValue(ShowSeparatorProperty);
        set => SetValue(ShowSeparatorProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the choice lowers a protection (its line is drawn in the warning colour while selected).</summary>
    public bool IsCaution
    {
        get => (bool)GetValue(IsCautionProperty);
        set => SetValue(IsCautionProperty, value);
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new ChoiceRowAutomationPeer(this);

    private static void OnIsSelectedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ChoiceRow row && UIElementAutomationPeer.FromElement(row) is AutomationPeer peer)
        {
            peer.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, e.OldValue, e.NewValue);
        }
    }

    private void Choose() => OnClick();

    private sealed class ChoiceRowAutomationPeer : ButtonAutomationPeer, ISelectionItemProvider
    {
        public ChoiceRowAutomationPeer(ChoiceRow owner)
            : base(owner)
        {
        }

        bool ISelectionItemProvider.IsSelected => ((ChoiceRow)Owner).IsSelected;

        IRawElementProviderSimple? ISelectionItemProvider.SelectionContainer => null;

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.SelectionItem ? this : base.GetPattern(patternInterface);

        void ISelectionItemProvider.Select()
        {
            if (!IsEnabled())
            {
                throw new ElementNotEnabledException();
            }

            ((ChoiceRow)Owner).Choose();
        }

        // One choice among a few: adding to or removing from the selection has no meaning.
        void ISelectionItemProvider.AddToSelection() => ((ISelectionItemProvider)this).Select();

        void ISelectionItemProvider.RemoveFromSelection()
        {
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.RadioButton;

        protected override string GetClassNameCore() => nameof(ChoiceRow);

        protected override string GetNameCore()
        {
            string name = base.GetNameCore();
            return string.IsNullOrEmpty(name) ? ((ChoiceRow)Owner).Label ?? string.Empty : name;
        }

        protected override string GetHelpTextCore()
        {
            string help = base.GetHelpTextCore();
            return string.IsNullOrEmpty(help) ? ((ChoiceRow)Owner).Description ?? string.Empty : help;
        }
    }
}
