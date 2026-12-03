// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Compatibility;

/// <summary>Compatibility helpers for radial and diameter dimensions (the project-level API exists from Revit 2025 only).</summary>
public static class DimensionCompatibility
{
    /// <summary>Refuses radial and diameter dimensions when the running Revit version cannot create them.</summary>
    /// <exception cref="BIMproxy.Core.Errors.BimproxyException">Revit 2024 has no API for radial or diameter dimensions in a project.</exception>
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
    /// <param name="document">The document.</param>
    /// <param name="view">The view where the dimension is visible.</param>
    /// <param name="arcReference">Reference of the arc.</param>
    /// <param name="diameter">True for a diameter dimension, false for a radius.</param>
    /// <returns>The new dimension element, or null when Revit refuses to create it.</returns>
    /// <exception cref="BIMproxy.Core.Errors.BimproxyException">Revit 2024 has no API for radial or diameter dimensions in a project.</exception>
    public static Element? CreateRadial(Document document, View view, Reference arcReference, bool diameter)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        EnsureRadialSupported();
#if REVIT2025_OR_GREATER
        // RadialDimension.Create(Document, View, Reference, bool): since Revit 2025.
        return RadialDimension.Create(document, view, arcReference, diameter);
#else
        _ = view;
        _ = arcReference;
        _ = diameter;
        return null;
#endif
    }
}
