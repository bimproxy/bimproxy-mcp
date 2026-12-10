// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// A row that is a button: it opens a sub-page or another page, or starts an action ("Add a folder…"). It shows
/// a label, an optional second line, an optional current value at the right (with an optional icon) and a
/// chevron.
/// </summary>
public sealed class NavRow : Button
{
    /// <summary>Identifies the <see cref="Label"/> dependency property.</summary>
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(NavRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Description"/> dependency property.</summary>
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(NavRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Value"/> dependency property.</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(NavRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="ValueIconKey"/> dependency property.</summary>
    public static readonly DependencyProperty ValueIconKeyProperty = DependencyProperty.Register(
        nameof(ValueIconKey), typeof(string), typeof(NavRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="ValueTone"/> dependency property.</summary>
    public static readonly DependencyProperty ValueToneProperty = DependencyProperty.Register(
        nameof(ValueTone), typeof(UiTone), typeof(NavRow), new PropertyMetadata(UiTone.Neutral));

    /// <summary>Identifies the <see cref="ShowSeparator"/> dependency property.</summary>
    public static readonly DependencyProperty ShowSeparatorProperty = DependencyProperty.Register(
        nameof(ShowSeparator), typeof(bool), typeof(NavRow), new PropertyMetadata(true));

    /// <summary>Identifies the <see cref="ShowChevron"/> dependency property.</summary>
    public static readonly DependencyProperty ShowChevronProperty = DependencyProperty.Register(
        nameof(ShowChevron), typeof(bool), typeof(NavRow), new PropertyMetadata(true));

    /// <summary>Identifies the <see cref="IsAction"/> dependency property.</summary>
    public static readonly DependencyProperty IsActionProperty = DependencyProperty.Register(
        nameof(IsAction), typeof(bool), typeof(NavRow), new PropertyMetadata(false));

    /// <summary>Gets or sets the label.</summary>
    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>Gets or sets the second line; empty hides it.</summary>
    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>Gets or sets the current value shown at the right; empty hides it.</summary>
    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>Gets or sets the key of an icon drawn before the value; empty hides it.</summary>
    public string ValueIconKey
    {
        get => (string)GetValue(ValueIconKeyProperty);
        set => SetValue(ValueIconKeyProperty, value);
    }

    /// <summary>Gets or sets the tone of the value and of its icon (a warning tone for a lowered protection).</summary>
    public UiTone ValueTone
    {
        get => (UiTone)GetValue(ValueToneProperty);
        set => SetValue(ValueToneProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether a hairline is drawn above the row (false for the first row).</summary>
    public bool ShowSeparator
    {
        get => (bool)GetValue(ShowSeparatorProperty);
        set => SetValue(ShowSeparatorProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the chevron is drawn (a row that opens something).</summary>
    public bool ShowChevron
    {
        get => (bool)GetValue(ShowChevronProperty);
        set => SetValue(ShowChevronProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the row starts an action: its label takes the accent colour.</summary>
    public bool IsAction
    {
        get => (bool)GetValue(IsActionProperty);
        set => SetValue(IsActionProperty, value);
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new NavRowAutomationPeer(this);

    private sealed class NavRowAutomationPeer : ButtonAutomationPeer
    {
        public NavRowAutomationPeer(NavRow owner)
            : base(owner)
        {
        }

        protected override string GetClassNameCore() => nameof(NavRow);

        // "Label, value": a screen reader hears where the row leads and what is set there now.
        protected override string GetNameCore()
        {
            string name = base.GetNameCore();
            if (!string.IsNullOrEmpty(name))
            {
                return name;
            }

            var row = (NavRow)Owner;
            return string.IsNullOrEmpty(row.Value) ? row.Label ?? string.Empty : row.Label + ", " + row.Value;
        }

        protected override string GetHelpTextCore()
        {
            string help = base.GetHelpTextCore();
            return string.IsNullOrEmpty(help) ? ((NavRow)Owner).Description ?? string.Empty : help;
        }
    }
}
