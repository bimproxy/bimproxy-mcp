// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BIMproxy.Revit.UI.Themes;

namespace BIMproxy.Revit.UI.Overlay;

/// <summary>
/// A small borderless window owned by the Revit main window and pinned to the top-right anchor. The pill window never takes
/// the focus (<c>WS_EX_NOACTIVATE</c>, <c>ShowActivated = false</c>, mouse clicks do not activate it); the menu window takes it
/// while it is open.
/// </summary>
public sealed class OverlayWindow : Window
{
    private static readonly Duration FadeDuration = new(TimeSpan.FromMilliseconds(150));

    private readonly bool _noActivate;
    private readonly TranslateTransform _slide = new(0, 6);
    private readonly ThemeManager _themeManager;
    private HwndSource? _hooked;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="content">The hosted view (stack or menu).</param>
    /// <param name="themeManager">Theme manager registering this window for live theme updates.</param>
    /// <param name="noActivate">True for the pill window that must never take the focus.</param>
    public OverlayWindow(FrameworkElement content, ThemeManager themeManager, bool noActivate)
    {
        if (content is null)
        {
            throw new ArgumentNullException(nameof(content));
        }

        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
        _noActivate = noActivate;

        ThemeManager.EnsureStructure(this);
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = !noActivate;
        Focusable = !noActivate;
        Topmost = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Opacity = 0;

        var host = new Grid { RenderTransform = _slide };
        host.Children.Add(content);
        Content = host;
        _themeManager.Register(this);
    }

    /// <summary>Gets the width of the window in physical pixels.</summary>
    public double PixelWidth => ActualWidth * Scale;

    /// <summary>Gets the DPI scale (1 at 100 %, 1.5 at 150 %) of the monitor the window is on.</summary>
    public double Scale
    {
        get
        {
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            return scale > 0 ? scale : 1;
        }
    }

    /// <summary>Binds this window's native owner to Revit's main window.</summary>
    /// <param name="ownerHandle">Revit main window handle.</param>
    public void SetRevitOwner(IntPtr ownerHandle)
    {
        if (ownerHandle != IntPtr.Zero)
        {
            _ = new WindowInteropHelper(this) { Owner = ownerHandle };
        }
    }

    /// <summary>Moves the window to a position given in physical screen pixels.</summary>
    /// <param name="pixelX">Left edge in pixels.</param>
    /// <param name="pixelY">Top edge in pixels.</param>
    public void MoveToPixels(double pixelX, double pixelY)
    {
        double scale = Scale;
        double left = pixelX / scale;
        double top = pixelY / scale;
        if (Math.Abs(Left - left) > 0.5)
        {
            Left = left;
        }

        if (Math.Abs(Top - top) > 0.5)
        {
            Top = top;
        }
    }

    /// <summary>Shows the window with a 150 ms fade and 6 px slide (none when Windows animations are off).</summary>
    public void ShowOverlay()
    {
        if (IsVisible)
        {
            return;
        }

        Show();
        if (_themeManager.IsReducedMotion)
        {
            Opacity = 1;
            _slide.Y = 0;
            return;
        }

        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, FadeDuration));
        _slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, FadeDuration));
    }

    /// <summary>
    /// Takes the keyboard focus for a moment so a card that needs the user (a script to read, then Allow or Refuse) can be reached
    /// without the mouse. The pill window never does it on its own: this is called only when such a card appears, and
    /// the no-activate style comes back as soon as the window loses the focus.
    /// </summary>
    /// <param name="focus">Puts the keyboard focus on the first card (runs once the window is active).</param>
    public void ActivateForKeyboard(Action focus)
    {
        if (focus is null)
        {
            throw new ArgumentNullException(nameof(focus));
        }

        if (!_noActivate || !IsVisible || _hooked is null)
        {
            return;
        }

        IntPtr handle = _hooked.Handle;
        int style = NativeMethods.GetWindowLong(handle, NativeMethods.GwlExStyle);
        _ = NativeMethods.SetWindowLong(handle, NativeMethods.GwlExStyle, style & ~NativeMethods.WsExNoActivate);
        _ = Activate();
        _ = Dispatcher.BeginInvoke(focus, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Hides the window.</summary>
    public void HideOverlay()
    {
        if (!IsVisible)
        {
            return;
        }

        RestoreNoActivate();

        BeginAnimation(OpacityProperty, null);
        _slide.BeginAnimation(TranslateTransform.YProperty, null);
        Opacity = 0;
        _slide.Y = 6;
        Hide();
    }

    /// <inheritdoc />
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (!_noActivate)
        {
            return;
        }

        if (PresentationSource.FromVisual(this) is not HwndSource source)
        {
            return;
        }

        IntPtr handle = source.Handle;
        int style = NativeMethods.GetWindowLong(handle, NativeMethods.GwlExStyle);
        _ = NativeMethods.SetWindowLong(handle, NativeMethods.GwlExStyle, style | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow);
        source.AddHook(OnWindowMessage);
        _hooked = source;
    }

    /// <inheritdoc />
    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        RestoreNoActivate();
    }

    private void RestoreNoActivate()
    {
        if (!_noActivate || _hooked is null)
        {
            return;
        }

        IntPtr handle = _hooked.Handle;
        int style = NativeMethods.GetWindowLong(handle, NativeMethods.GwlExStyle);
        if ((style & NativeMethods.WsExNoActivate) == 0)
        {
            _ = NativeMethods.SetWindowLong(handle, NativeMethods.GwlExStyle, style | NativeMethods.WsExNoActivate);
        }
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        _hooked?.RemoveHook(OnWindowMessage);
        _hooked = null;
        base.OnClosed(e);
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !_noActivate)
        {
            EscapePressed?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    /// <summary>Raised when Escape is pressed in the menu window.</summary>
    public event EventHandler? EscapePressed;

    // A click on a button of the pill must not activate the window: Revit keeps the focus.
    private static IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WmMouseActivate)
        {
            handled = true;
            return new IntPtr(NativeMethods.MaNoActivate);
        }

        return IntPtr.Zero;
    }
}
