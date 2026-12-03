// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Presentation;

/// <summary>Where the anchor area comes from.</summary>
public enum AnchorSource
{
    /// <summary>The last reading made through the Revit API is recent enough.</summary>
    Api,

    /// <summary>No recent API reading: the main window rectangle (Win32) below the ribbon.</summary>
    Fallback,
}

/// <summary>What the overlay does with the anchor right now.</summary>
public enum AnchorDecision
{
    /// <summary>A fresh API reading is available: place the overlay on it.</summary>
    UseApi,

    /// <summary>A reading was requested a moment ago and has not arrived yet: show nothing new and move nothing.</summary>
    Wait,

    /// <summary>No reading arrived in time (Revit busy, modal dialog): use the main window rectangle.</summary>
    UseFallback,
}

/// <summary>Pure geometry of the top-right anchor, in screen pixels (no WPF, no Revit API).</summary>
public static class OverlayPlacement
{
    /// <summary>Distance between the anchor area edge and the overlay, in device-independent pixels.</summary>
    public const double InsetDip = 12;

    /// <summary>
    /// Fixed offset below the top of the Revit main window (the ribbon), in device-independent pixels (scaled by the DPI),
    /// used when the area comes from the main window rectangle and not from a view.
    /// </summary>
    public const double RibbonHeightDip = 160;

    /// <summary>An API reading older than this is not trusted: Revit may be busy or showing a modal dialog.</summary>
    public static readonly TimeSpan MaxAnchorAge = TimeSpan.FromSeconds(2);

    /// <summary>Chooses the anchor source from the age of the last API reading.</summary>
    /// <param name="lastReadAt">When the last API reading was made, or null when there is none.</param>
    /// <param name="now">Current time.</param>
    /// <returns><see cref="AnchorSource.Api"/> when the reading is at most <see cref="MaxAnchorAge"/> old, otherwise <see cref="AnchorSource.Fallback"/>.</returns>
    public static AnchorSource ChooseSource(DateTimeOffset? lastReadAt, DateTimeOffset now) =>
        lastReadAt is { } at && now - at <= MaxAnchorAge ? AnchorSource.Api : AnchorSource.Fallback;

    /// <summary>
    /// Decides what to do with the anchor: a fresh reading is used; while a requested reading is still pending for less than
    /// <see cref="MaxAnchorAge"/> the overlay waits (it never first appears at the fallback place and then jumps); only after
    /// that timeout, or when nothing was requested, the main window fallback is used.
    /// </summary>
    /// <param name="lastReadAt">When the last API reading was made, or null when there is none.</param>
    /// <param name="pendingSince">When the oldest still unanswered reading request was made, or null when none is pending.</param>
    /// <param name="now">Current time.</param>
    /// <returns>The decision.</returns>
    public static AnchorDecision Decide(DateTimeOffset? lastReadAt, DateTimeOffset? pendingSince, DateTimeOffset now)
    {
        if (ChooseSource(lastReadAt, now) == AnchorSource.Api)
        {
            return AnchorDecision.UseApi;
        }

        return pendingSince is { } since && now - since < MaxAnchorAge ? AnchorDecision.Wait : AnchorDecision.UseFallback;
    }

    /// <summary>Gets a value indicating whether a rectangle can host the overlay (not minimized, not collapsed).</summary>
    /// <param name="left">Left edge in pixels.</param>
    /// <param name="top">Top edge in pixels.</param>
    /// <param name="right">Right edge in pixels.</param>
    /// <param name="bottom">Bottom edge in pixels.</param>
    /// <returns>True when the rectangle is a real, visible area.</returns>
    public static bool IsUsable(int left, int top, int right, int bottom) =>
        right - left >= 200 && bottom - top >= 100 && left > -30000 && top > -30000;

    /// <summary>Gets the top-left corner of an overlay of a given width pinned to the top-right of an area.</summary>
    /// <param name="areaLeft">Area left edge in pixels.</param>
    /// <param name="areaTop">Area top edge in pixels.</param>
    /// <param name="areaRight">Area right edge in pixels.</param>
    /// <param name="overlayWidth">Overlay width in pixels.</param>
    /// <param name="inset">Inset in pixels.</param>
    /// <returns>The top-left corner in pixels; the overlay never starts left of the area.</returns>
    public static (double X, double Y) TopRight(double areaLeft, double areaTop, double areaRight, double overlayWidth, double inset)
    {
        double x = areaRight - inset - overlayWidth;
        if (x < areaLeft)
        {
            x = areaLeft;
        }

        return (x, areaTop + inset);
    }
}
