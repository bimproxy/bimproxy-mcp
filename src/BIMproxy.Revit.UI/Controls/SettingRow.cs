// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// One row of a <see cref="SettingsGroup"/>: a label, an optional second line, and one control at the right
/// (the content). A locked row (a setting managed by the organization) stays readable and focusable and shows a
/// lock before its control.
/// </summary>
public sealed class SettingRow : ContentControl
{
    /// <summary>Identifies the <see cref="Label"/> dependency property.</summary>
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(SettingRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Description"/> dependency property.</summary>
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Detail"/> dependency property.</summary>
    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail), typeof(object), typeof(SettingRow), new PropertyMetadata(null));

    /// <summary>Identifies the <see cref="ShowSeparator"/> dependency property.</summary>
    public static readonly DependencyProperty ShowSeparatorProperty = DependencyProperty.Register(
        nameof(ShowSeparator), typeof(bool), typeof(SettingRow), new PropertyMetadata(true));

    /// <summary>Identifies the <see cref="IsLocked"/> dependency property.</summary>
    public static readonly DependencyProperty IsLockedProperty = DependencyProperty.Register(
        nameof(IsLocked), typeof(bool), typeof(SettingRow), new PropertyMetadata(false, OnIsLockedChanged));

    /// <summary>Initializes a new instance.</summary>
    public SettingRow()
    {
        Focusable = false;
        IsTabStop = false;
    }

    /// <summary>Gets or sets the one-line label.</summary>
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

    /// <summary>Gets or sets a compact control shown under the label, before the second line (a choice that belongs to the row); null hides it.</summary>
    public object? Detail
    {
        get => GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether a hairline is drawn above the row (false for the first row).</summary>
    public bool ShowSeparator
    {
        get => (bool)GetValue(ShowSeparatorProperty);
        set => SetValue(ShowSeparatorProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the setting is managed and cannot be changed here.</summary>
    public bool IsLocked
    {
        get => (bool)GetValue(IsLockedProperty);
        set => SetValue(IsLockedProperty, value);
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new SettingRowAutomationPeer(this);

    private static void OnIsLockedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SettingRow row)
        {
            // A locked row can be reached with the keyboard, so the reason can be read (it is the second line).
            bool locked = (bool)e.NewValue;
            row.Focusable = locked;
            row.IsTabStop = locked;
        }
    }

    private sealed class SettingRowAutomationPeer : FrameworkElementAutomationPeer
    {
        public SettingRowAutomationPeer(SettingRow owner)
            : base(owner)
        {
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        protected override string GetClassNameCore() => nameof(SettingRow);

        protected override string GetNameCore() => ((SettingRow)Owner).Label ?? string.Empty;

        protected override string GetHelpTextCore() => ((SettingRow)Owner).Description ?? string.Empty;
    }
}
