// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Compatibility;

/// <summary>Compatibility helpers for radial and diameter dimensions.</summary>
public static class DimensionCompatibility
{
    /// <summary>Refuses radial and diameter dimensions when the running Revit version cannot create them.</summary>
    public static void EnsureRadialSupported()
    {
#if !REVIT2025_OR_GREATER
        throw new BIMproxy.Core.Errors.BimproxyException(
            BIMproxy.Contracts.Responses.ErrorCodes.InvalidArguments,
            "Radial and diameter dimensions need Revit 2025 or later.",
            "Use a linear dimension, or run the request on Revit 2025 or later.");
#endif
    }

    /// <summary>Creates a radial or diameter dimension on an arc reference.</summary>
    public static Element? CreateRadial(Document document, View view, Reference arcReference, bool diameter)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        EnsureRadialSupported();
#if REVIT2025_OR_GREATER
        // Revit 2025+
        return RadialDimension.Create(document, view, arcReference, diameter);
#else
        _ = view;
        _ = arcReference;
        _ = diameter;
        return null;
#endif
    }
}
