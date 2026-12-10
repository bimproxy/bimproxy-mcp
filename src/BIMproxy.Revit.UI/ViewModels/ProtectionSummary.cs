// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>
/// What the Status page and the menu say about the protections in force: the privacy level, the approval mode
/// and, only when scripts are on, the expert mode. Text keys and tones only, no WPF type: unit tested without a
/// window.
/// </summary>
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
