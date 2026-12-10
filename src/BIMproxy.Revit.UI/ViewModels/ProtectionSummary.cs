// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>
/// What the Status page and the menu say about the protections in force: the privacy level, the approval mode and,
/// only when scripts are on, the expert mode. Text keys and tones only, no WPF type: unit tested without a window.
/// </summary>
/// <param name="PrivacyLabelKey">Text key of the privacy level in use.</param>
/// <param name="PrivacyTone">Tone of the shield: calm while data is masked, a warning when nothing is masked.</param>
/// <param name="ApprovalValueKey">Text key of the approval mode: on or off.</param>
/// <param name="ShowExpert">True when the expert mode row is shown (scripts are not off).</param>
/// <param name="ExpertValueKey">Text key of the script mode in force.</param>
/// <param name="ExpertTone">Tone of the expert mode value: always a warning when shown.</param>
public sealed record ProtectionSummary(
    string PrivacyLabelKey,
    UiTone PrivacyTone,
    string ApprovalValueKey,
    bool ShowExpert,
    string ExpertValueKey,
    UiTone ExpertTone)
{
    /// <summary>Icon shown next to the privacy level.</summary>
    public const string PrivacyIconKey = "Icon.Shield";

    /// <summary>Builds the summary from the settings in force.</summary>
    /// <param name="privacy">Privacy level in use now (the one Revit started with).</param>
    /// <param name="approvalOn">True when the user asked to approve actions in the BIMproxy window.</param>
    /// <param name="scripts">Script mode of the expert settings.</param>
    public static ProtectionSummary From(PrivacyLevel privacy, bool approvalOn, ExpertMode scripts)
    {
        string privacyKey = privacy switch
        {
            PrivacyLevel.Strict => "Privacy_Strict",
            PrivacyLevel.Open => "Privacy_Open",
            _ => "Privacy_Protected",
        };

        // Open is a choice of the user, not an error: a warning tone, never red.
        UiTone privacyTone = privacy == PrivacyLevel.Open ? UiTone.Warn : UiTone.Ok;

        string expertKey = scripts switch
        {
            ExpertMode.AskEachTime => "Settings_ExpertModeAsk",
            // Short form for the Status row value (34 characters at most); the choice row says it in full.
            ExpertMode.TrustUntilRevitCloses => "Status_ExpertTrust",
            _ => "Settings_ExpertModeOff",
        };

        bool showExpert = scripts != ExpertMode.Off;
        return new ProtectionSummary(
            privacyKey,
            privacyTone,
            approvalOn ? "Status_ApprovalOn" : "Status_ApprovalOff",
            showExpert,
            expertKey,
            showExpert ? UiTone.Warn : UiTone.Neutral);
    }
}
