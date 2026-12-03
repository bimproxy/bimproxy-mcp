// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using BIMproxy.Revit.UI.Compatibility;

namespace BIMproxy.Revit.UI.Themes;

/// <summary>Active visual theme applied to BIMproxy WPF surfaces.</summary>
public enum BimproxyTheme
{
    /// <summary>Windows 11 Fluent light palette.</summary>
    Light,

    /// <summary>Windows 11 Fluent dark palette.</summary>
    Dark,

    /// <summary>Windows High Contrast system colours.</summary>
    HighContrast,
}

/// <summary>
/// Manages BIMproxy's live <see cref="ResourceDictionary"/> theme across the dockable panel,
/// expanded window, and ribbon icon renderer. Follows Revit's theme and Windows High Contrast / reduced motion.
/// </summary>
public sealed class ThemeManager : IDisposable
{
    private const string AssemblyPrefix = "/BIMproxy.Revit.UI;component/Themes/";

    [ThreadStatic]
    private static ResourceDictionary? s_structure;

    private readonly Dispatcher _dispatcher;
    private readonly RevitThemeBridge? _revitBridge;
    private readonly List<WeakReference<FrameworkElement>> _targets = [];
    private BimproxyTheme _currentTheme;
    private bool _isReducedMotion;
    private bool _disposed;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="dispatcher">UI dispatcher (Revit main thread).</param>
    /// <param name="revitBridge">Optional Revit theme bridge; when null, starts in Light (or HighContrast).</param>
    public ThemeManager(Dispatcher dispatcher, RevitThemeBridge? revitBridge = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _revitBridge = revitBridge;
        _isReducedMotion = !SystemParameters.ClientAreaAnimation;
        _currentTheme = DetectCurrentTheme(revitBridge is not null && RevitThemeBridge.IsRevitDarkTheme());

        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        if (_revitBridge is not null)
        {
            _revitBridge.DarkThemeChanged += OnRevitDarkThemeChanged;
        }
    }

    /// <summary>Raised on the UI thread when <see cref="CurrentTheme"/> changes.</summary>
    public event EventHandler<BimproxyTheme>? ThemeChanged;

    /// <summary>Raised on the UI thread when <see cref="IsReducedMotion"/> changes.</summary>
    public event EventHandler<bool>? ReducedMotionChanged;

    /// <summary>Gets the active theme mode.</summary>
    public BimproxyTheme CurrentTheme => _currentTheme;

    /// <summary>Gets a value indicating whether Windows animations are turned off (reduced motion).</summary>
    public bool IsReducedMotion => _isReducedMotion;

    /// <summary>Creates a fresh <see cref="ResourceDictionary"/> bundle (Tokens + Icons + Controls) for a theme.</summary>
    /// <param name="mode">Theme mode.</param>
    /// <returns>The merged resource dictionary.</returns>
    public static ResourceDictionary CreateThemeResources(BimproxyTheme mode)
    {
        string tokenFile = mode switch
        {
            BimproxyTheme.Dark => "Tokens.Dark.xaml",
            BimproxyTheme.HighContrast => "Tokens.HighContrast.xaml",
            _ => "Tokens.Light.xaml",
        };

        var bundle = new ResourceDictionary();
        bundle.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(AssemblyPrefix + tokenFile, UriKind.Relative) });
        bundle.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(AssemblyPrefix + "Icons.xaml", UriKind.Relative) });
        bundle.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(AssemblyPrefix + "Controls.xaml", UriKind.Relative) });
        return bundle;
    }

    /// <summary>Applies a specific theme directly to a root visual (used for live views and off-screen captures).</summary>
    /// <param name="element">Root WPF element.</param>
    /// <param name="mode">Theme mode to apply.</param>
    public static void ApplyToElement(FrameworkElement element, BimproxyTheme mode)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        string tokenFile = mode switch
        {
            BimproxyTheme.Dark => "Tokens.Dark.xaml",
            BimproxyTheme.HighContrast => "Tokens.HighContrast.xaml",
            _ => "Tokens.Light.xaml",
        };

        element.Resources.MergedDictionaries.Clear();
        element.Resources.MergedDictionaries.Add(Structure);
        element.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(AssemblyPrefix + tokenFile, UriKind.Relative) });
    }

    /// <summary>
    /// Merges the theme-independent resources (sizes, type, icons, styles) into a view before its
    /// <c>InitializeComponent</c>. Revit has no WPF <c>Application</c> resources, so <c>StaticResource</c> lookups made
    /// while a view loads only find what the view itself holds. Colours stay <c>DynamicResource</c> and come from the
    /// root registered with <see cref="Register"/>.
    /// </summary>
    /// <param name="element">View about to load its XAML.</param>
    public static void EnsureStructure(FrameworkElement element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (!element.Resources.MergedDictionaries.Contains(Structure))
        {
            element.Resources.MergedDictionaries.Add(Structure);
        }
    }

    private static ResourceDictionary Structure
    {
        get
        {
            if (s_structure is null)
            {
                var structure = new ResourceDictionary();
                structure.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(AssemblyPrefix + "Tokens.Common.xaml", UriKind.Relative) });
                structure.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(AssemblyPrefix + "Icons.xaml", UriKind.Relative) });
                structure.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(AssemblyPrefix + "Controls.xaml", UriKind.Relative) });
                s_structure = structure;
            }

            return s_structure;
        }
    }

    /// <summary>Registers a root element so it receives live theme updates automatically.</summary>
    /// <param name="element">Root WPF element.</param>
    public void Register(FrameworkElement element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        ApplyToElement(element, _currentTheme);
        PruneDeadTargets();
        _targets.Add(new WeakReference<FrameworkElement>(element));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        if (_revitBridge is not null)
        {
            _revitBridge.DarkThemeChanged -= OnRevitDarkThemeChanged;
            _revitBridge.Dispose();
        }
    }

    private void OnRevitDarkThemeChanged(object? sender, bool isDark) =>
        _dispatcher.BeginInvokeSafe(() => UpdateTheme(DetectCurrentTheme(isDark)));

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(SystemParameters.HighContrast), StringComparison.Ordinal))
        {
            bool isDark = _revitBridge is not null && RevitThemeBridge.IsRevitDarkTheme();
            _dispatcher.BeginInvokeSafe(() => UpdateTheme(DetectCurrentTheme(isDark)));
        }
        else if (string.Equals(e.PropertyName, nameof(SystemParameters.ClientAreaAnimation), StringComparison.Ordinal))
        {
            bool reduced = !SystemParameters.ClientAreaAnimation;
            _dispatcher.BeginInvokeSafe(() =>
            {
                if (_isReducedMotion != reduced)
                {
                    _isReducedMotion = reduced;
                    ReducedMotionChanged?.Invoke(this, reduced);
                }
            });
        }
    }

    private void UpdateTheme(BimproxyTheme next)
    {
        if (_currentTheme == next)
        {
            return;
        }

        _currentTheme = next;
        PruneDeadTargets();
        for (int i = 0; i < _targets.Count; i++)
        {
            if (_targets[i].TryGetTarget(out FrameworkElement? element))
            {
                ApplyToElement(element, next);
            }
        }

        ThemeChanged?.Invoke(this, next);
    }

    private void PruneDeadTargets()
    {
        for (int i = _targets.Count - 1; i >= 0; i--)
        {
            if (!_targets[i].TryGetTarget(out _))
            {
                _targets.RemoveAt(i);
            }
        }
    }

    private static BimproxyTheme DetectCurrentTheme(bool revitIsDark)
    {
        if (SystemParameters.HighContrast)
        {
            return BimproxyTheme.HighContrast;
        }

        return revitIsDark ? BimproxyTheme.Dark : BimproxyTheme.Light;
    }
}
