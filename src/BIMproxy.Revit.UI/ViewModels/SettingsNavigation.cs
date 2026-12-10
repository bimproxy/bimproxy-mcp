// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>What the Settings page shows: its main list, or one of its two sub-pages.</summary>
public enum SettingsSubPage
{
    /// <summary>The main list of settings.</summary>
    Main,

    /// <summary>Safety thresholds and the safety stop for loops.</summary>
    SafetyLimits,

    /// <summary>Expert mode: scripts, their permissions, answers to Revit dialogs.</summary>
    Expert,
}

/// <summary>
/// Navigation inside the Settings page: one level down and back. No WPF type: unit tested without a window.
/// </summary>
public sealed class SettingsNavigation
{
    /// <summary>Gets what is shown now.</summary>
    public SettingsSubPage Current { get; private set; } = SettingsSubPage.Main;

    /// <summary>Gets a value indicating whether a sub-page is shown (the back row is then available).</summary>
    public bool CanGoBack => Current != SettingsSubPage.Main;

    /// <summary>Shows a sub-page (or the main list). Returns false when it is already shown.</summary>
    /// <param name="page">What to show.</param>
    public bool Open(SettingsSubPage page)
    {
        if (Current == page)
        {
            return false;
        }

        Current = page;
        return true;
    }

    /// <summary>Goes back to the main list. Returns false when the main list is already shown.</summary>
    public bool Back() => Open(SettingsSubPage.Main);

    /// <summary>
    /// The user left the Settings page for another page of the window: coming back shows the main list, never a
    /// sub-page opened earlier. Returns false when nothing changed.
    /// </summary>
    public bool LeavePage() => Open(SettingsSubPage.Main);
}
