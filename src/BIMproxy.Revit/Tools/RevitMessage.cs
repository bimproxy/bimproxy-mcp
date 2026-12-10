// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Revit.Tools;

/// <summary>The one way to put the message of a Revit exception into a BIMproxy message.</summary>
internal static class RevitMessage
{
    private const int MaxLength = 300;

    /// <summary>Gets the message of <paramref name="ex"/>, free of local paths and bounded in length.</summary>
    public static string Of(Exception ex)
    {
        if (ex is null)
        {
            throw new ArgumentNullException(nameof(ex));
        }

        return Bound(ex.Message);
    }

    /// <summary>Masks the local paths of <paramref name="message"/> and bounds its length.</summary>
    public static string Bound(string? message)
    {
        string masked = EgressFilter.MaskLocalPaths(message ?? string.Empty).Trim();
        return BoundedText.CutAtWordBoundary(masked, MaxLength);
    }
}
