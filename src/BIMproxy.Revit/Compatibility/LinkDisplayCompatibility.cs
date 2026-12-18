// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Compatibility;

/// <summary>Per-link detail level overrides, which Revit 2025 added to <see cref="RevitLinkGraphicsSettings"/>.</summary>
internal static class LinkDisplayCompatibility
{
    /// <summary>Refuses the custom detail level when the running Revit cannot set it.</summary>
    public static void EnsureCustomSupported()
    {
#if !REVIT2025_OR_GREATER
        throw new BIMproxy.Core.Errors.BimproxyException(
            BIMproxy.Contracts.Responses.ErrorCodes.InvalidArguments,
            "A custom link detail level needs Revit 2025 or later.",
            "Use byHostView or byLinkView, or run the request on Revit 2025 or later.");
#endif
    }

    /// <summary>Gives a link its own detail level.</summary>
    public static void SetCustomDetail(RevitLinkGraphicsSettings settings, ViewDetailLevel level)
    {
        EnsureCustomSupported();
#if REVIT2025_OR_GREATER
        settings.SetViewDetailLevel(LinkVisibility.Custom, level);
#else
        _ = settings;
        _ = level;
#endif
    }

    /// <summary>Reads the own detail level of a link, or null when it follows another view.</summary>
    public static ViewDetailLevel? ReadCustomDetail(RevitLinkGraphicsSettings settings)
    {
#if REVIT2025_OR_GREATER
        return settings.GetViewDetailLevelType() == LinkVisibility.Custom ? settings.GetViewDetailLevel() : null;
#else
        _ = settings;
        return null;
#endif
    }
}
