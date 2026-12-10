// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Revit.UI.Resources;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Localized accessible names for the regions of the UI whose name cannot come from a view model binding
/// (static XAML: <c>AutomationProperties.Name="{x:Static controls:AutomationText.HistoryCalls}"</c>). The
/// language is read once, as the view loads.
/// </summary>
public static class AutomationText
{
    /// <summary>Gets the name of the expanded BIMproxy window.</summary>
    public static string ExpandedView => UiStrings.Get("Automation_ExpandedView");

    /// <summary>Gets the name of the expert mode settings section.</summary>
    public static string ExpertSettings => UiStrings.Get("Automation_ExpertSettings");

    /// <summary>Gets the name of the list of the last actions of the AI (Status page).</summary>
    public static string LiveActivity => UiStrings.Get("Automation_LiveActivity");

    /// <summary>Gets the name of the read-only box that shows the code of a script before it is allowed.</summary>
    public static string ScriptCode => UiStrings.Get("Automation_ScriptCode");

    /// <summary>Gets the name of the history list.</summary>
    public static string HistoryCalls => UiStrings.Get("Automation_HistoryCalls");

    /// <summary>Gets the name of the images the AI received.</summary>
    public static string ImagesSent => UiStrings.Get("Automation_ImagesSent");

    /// <summary>Gets the name of the "What the AI sees" list.</summary>
    public static string AiSees => UiStrings.Get("Automation_AiSees");

    /// <summary>Gets the name of the request JSON viewer.</summary>
    public static string RequestJson => UiStrings.Get("Automation_RequestJson");

    /// <summary>Gets the name of the raw response JSON viewer.</summary>
    public static string ResponseJson => UiStrings.Get("Automation_ResponseJson");

    /// <summary>Gets the status a screen reader announces for the selected choice of a group of buttons.</summary>
    public static string Selected => UiStrings.Get("Automation_Selected");
}
