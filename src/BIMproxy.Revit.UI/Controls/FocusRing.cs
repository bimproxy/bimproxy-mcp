// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Shows the focus ring only to who uses the keyboard: a click hides it, a key brings it back. WPF alone also shows it
/// when the code moves the focus after a click (back from a sub-page of Settings).
/// </summary>
public sealed class FocusRing : INotifyPropertyChanged
{
    private bool _isVisible;

    private FocusRing()
    {
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the state the focus ring styles are bound to.</summary>
    public static FocusRing State { get; } = new();

    /// <summary>Gets a value indicating whether the last input was the keyboard.</summary>
    public bool IsVisible
    {
        get => _isVisible;
        private set
        {
            if (_isVisible != value)
            {
                _isVisible = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
            }
        }
    }

    /// <summary>Follows the input of a view, handled events included.</summary>
    public static void Follow(UIElement root)
    {
        root.AddHandler(UIElement.PreviewMouseDownEvent, (MouseButtonEventHandler)OnMouseDown, handledEventsToo: true);
        root.AddHandler(UIElement.PreviewKeyDownEvent, (KeyEventHandler)OnKeyDown, handledEventsToo: true);
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs e) => State.IsVisible = false;

    private static void OnKeyDown(object sender, KeyEventArgs e) => State.IsVisible = true;
}
